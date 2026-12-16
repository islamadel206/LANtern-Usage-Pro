using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Lantern.App.Controls;
using Lantern.App.Services;
using Lantern.App.ViewModels;
using Lantern.Core.Control;
using Lantern.Core.Devices;
using Lantern.Core.Networking;
using Lantern.Core.Settings;
using Lantern.Core.Usage;

namespace Lantern.App;

public partial class MainWindow : Window
{
    private const int MaxWebsiteActivityRows = 250;
    private static readonly HttpClient UpdateHttpClient = new()
    {
        Timeout = TimeSpan.FromSeconds(5),
    };
    private readonly DeviceRegistry registry = new();
    private readonly TrafficPolicy policy = new(trackAllDeviceUsage: false);
    private readonly SettingsStore settingsStore = new();
    private readonly UsageStore usageStore = new();
    private readonly SemaphoreSlim identitySaveSync = new(1, 1);
    private readonly SemaphoreSlim settingsSaveSync = new(1, 1);
    private readonly object pendingSettingsChangeSync = new();
    private readonly HashSet<Task> pendingSettingsChanges = [];
    private Exception? pendingSettingsChangeFailure;
    private long settingsRevision;
    private readonly Dictionary<string, DeviceUsageViewModel> usageRowIndex =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> notifiedQuotaDevices =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly UsageChartChoice allDevicesChoice = new(null, "All devices");
    private DateTimeOffset lastUsageSave = DateTimeOffset.MinValue;
    private bool usageSaveInProgress;
    private bool loadingUsageSettings;
    private readonly DispatcherTimer refreshTimer;
    private readonly Dictionary<string, DeviceViewModel> deviceIndex =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DeviceActivityViewModel> websiteActivityIndex =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DeviceActivityGroupViewModel> websiteActivityGroupIndex =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly TrafficHistory trafficHistory = new(TrafficSamplingProfile.Capacity, TrafficSamplingProfile.Retention);
    private readonly GitHubUpdateChecker updateChecker = new(UpdateHttpClient);
    private PcapLanEngine engine;
    private AppSettings settings = new();
    private DateTimeOffset? controlStartedAt;
    private bool operationInProgress;
    private bool closingInProgress;
    private bool closeAfterStop;
    private bool exitRequested;
    private bool trayIconUnavailable;
    private WindowState stateBeforeTray = WindowState.Normal;
    private System.Windows.Forms.NotifyIcon? trayIcon;
    private System.Drawing.Icon? trayIconImage;
    private bool settingsDirty;

    public string VersionText =>
        $"v{(typeof(MainWindow).Assembly.GetName().Version ?? new Version()).ToString(3)}";

    public MainWindow()
    {
        // Optional: drop the IEEE "oui.csv" (or a Wireshark "manuf") next to the exe for full vendor coverage.
        foreach (var name in new[] { "oui.csv", "manuf" })
        {
            Lantern.Core.Devices.VendorDatabase.Default.LoadFile(Path.Combine(AppContext.BaseDirectory, name));
        }

        InitializeComponent();
        FitWindowToScreen();
        StateChanged += (_, _) => AdjustMaximizedBorder();
        DataContext = this;
        SidebarVersionText.Text = VersionText;
        DomainPresetSelector.ItemsSource = DomainPresets;
        engine = new PcapLanEngine(registry, policy);
        engine.StatusChanged += Engine_OnStatusChanged;
        engine.StateChanged += Engine_OnStateChanged;
        engine.DeviceIdentityLearned += Engine_OnDeviceIdentityLearned;
        engine.DeviceDomainObserved += Engine_OnDeviceDomainObserved;
        refreshTimer = new DispatcherTimer(
            TrafficSamplingProfile.Interval,
            DispatcherPriority.Background,
            RefreshDevices,
            Dispatcher);
        Loaded += MainWindow_OnLoaded;
        Closing += MainWindow_OnClosing;
        Closed += MainWindow_OnClosed;

        DeviceView = CollectionViewSource.GetDefaultView(Devices);
        DeviceView.Filter = FilterDevice;
        DeviceView.SortDescriptions.Add(
            new SortDescription(nameof(DeviceViewModel.IsProtected), ListSortDirection.Ascending));
        DeviceView.SortDescriptions.Add(
            new SortDescription(nameof(DeviceViewModel.DisplayName), ListSortDirection.Ascending));

        var activityView = CollectionViewSource.GetDefaultView(WebsiteActivity);
        activityView.SortDescriptions.Add(
            new SortDescription(nameof(DeviceActivityViewModel.LastSeen), ListSortDirection.Descending));

        var groupView = CollectionViewSource.GetDefaultView(DeviceActivityGroups);
        groupView.SortDescriptions.Add(
            new SortDescription(nameof(DeviceActivityGroupViewModel.DeviceName), ListSortDirection.Ascending));

        var domainRuleView = CollectionViewSource.GetDefaultView(DomainRules);
        domainRuleView.SortDescriptions.Add(
            new SortDescription(nameof(DomainRuleViewModel.DeviceName), ListSortDirection.Ascending));
        domainRuleView.SortDescriptions.Add(
            new SortDescription(nameof(DomainRuleViewModel.Domain), ListSortDirection.Ascending));

        var domainPresetRuleView = CollectionViewSource.GetDefaultView(DomainPresetRules);
        domainPresetRuleView.SortDescriptions.Add(
            new SortDescription(nameof(DomainPresetRuleViewModel.DeviceName), ListSortDirection.Ascending));
        domainPresetRuleView.SortDescriptions.Add(
            new SortDescription(nameof(DomainPresetRuleViewModel.PresetName), ListSortDirection.Ascending));

        SetVisiblePage(OverviewSection);
    }

    public ObservableCollection<DeviceViewModel> Devices { get; } = [];

    public ICollectionView DeviceView { get; private set; } = null!;

    public ObservableCollection<DeviceActivityViewModel> WebsiteActivity { get; } = [];

    public ObservableCollection<DeviceActivityGroupViewModel> DeviceActivityGroups { get; } = [];

    public ObservableCollection<DeviceViewModel> DomainRuleDevices { get; } = [];

    public ObservableCollection<DeviceUsageViewModel> UsageRows { get; } = [];

    public ObservableCollection<UsageChartChoice> UsageChartChoices { get; } = [];

    public ObservableCollection<DomainRuleViewModel> DomainRules { get; } = [];

    public ObservableCollection<DomainPresetRuleViewModel> DomainPresetRules { get; } = [];

    public IReadOnlyList<DomainBlockPreset> DomainPresets => DomainBlockPresetCatalog.All;

    /// <summary>
    /// The window is designed for 1440x900. On a smaller screen (or with Windows scaling
    /// at 125-150%) that is bigger than the screen, which pushed the minimize / maximize /
    /// close buttons off-screen. Shrink it to fit the usable desktop area.
    /// </summary>
    private void FitWindowToScreen()
    {
        var area = SystemParameters.WorkArea;
        MinWidth = Math.Min(MinWidth, Math.Max(640, area.Width - 40));
        MinHeight = Math.Min(MinHeight, Math.Max(480, area.Height - 40));
        Width = Math.Min(Width, Math.Max(MinWidth, area.Width * 0.96));
        Height = Math.Min(Height, Math.Max(MinHeight, area.Height * 0.94));
    }

    /// <summary>
    /// A borderless window with a custom title bar overshoots the screen by the resize
    /// border when maximized, which cuts off the buttons. Pull the content back in.
    /// </summary>
    private void AdjustMaximizedBorder()
    {
        BorderThickness = WindowState == WindowState.Maximized
            ? SystemParameters.WindowResizeBorderThickness
            : new Thickness(0);
    }

    /// <summary>
    /// Lists and grids inside the page used to swallow the mouse wheel, so the page
    /// stopped scrolling when the pointer was over them. Scroll the page instead,
    /// unless the pointer is over something that can still scroll by itself.
    /// </summary>
    private void Window_OnPreviewMouseWheel(object sender, MouseWheelEventArgs eventArgs)
    {
        if (eventArgs.Handled || eventArgs.OriginalSource is not DependencyObject source)
        {
            return;
        }

        var insideMainScroller = false;
        for (DependencyObject? node = source; node is not null; node = GetParentNode(node))
        {
            if (ReferenceEquals(node, MainScrollViewer))
            {
                insideMainScroller = true;
                break;
            }

            if (node is ComboBox { IsDropDownOpen: true } or
                ComboBoxItem or
                System.Windows.Controls.Primitives.Popup)
            {
                return;
            }

            if (node is ScrollViewer inner)
            {
                var canScrollUp = inner.VerticalOffset > 0;
                var canScrollDown = inner.VerticalOffset < inner.ScrollableHeight;
                if ((eventArgs.Delta > 0 && canScrollUp) || (eventArgs.Delta < 0 && canScrollDown))
                {
                    return;
                }
            }
        }

        if (!insideMainScroller)
        {
            return;
        }

        MainScrollViewer.ScrollToVerticalOffset(MainScrollViewer.VerticalOffset - eventArgs.Delta);
        eventArgs.Handled = true;
    }

    private static DependencyObject? GetParentNode(DependencyObject node) =>
        node is Visual or System.Windows.Media.Media3D.Visual3D
            ? VisualTreeHelper.GetParent(node)
            : LogicalTreeHelper.GetParent(node);

    private async void MainWindow_OnLoaded(object sender, RoutedEventArgs eventArgs)
    {
        InitializeTrayIcon();
        settings = await settingsStore.LoadAsync();
        policy.TrackAllDeviceUsage = settings.TrackAllDeviceUsage;
        LoadDomainRulesFromSettings();
        await InitializeUsageAsync();
        var adapters = WindowsAdapterService.GetUsableAdapters();
        AdapterSelector.ItemsSource = adapters;
        AdapterSelector.SelectedIndex = adapters.Count > 0 ? 0 : -1;
        UpdateAdapterSummary();
        if (adapters.Count == 0)
        {
            SetStatus("No active IPv4 adapter with a gateway was found.", false);
            StartButton.IsEnabled = false;
        }

        await CheckForUpdatesAsync();
    }

    private async Task CheckForUpdatesAsync()
    {
        var checkedAt = DateTimeOffset.UtcNow;
        if (!GitHubUpdateChecker.ShouldCheck(
                settings.DisableUpdateChecks,
                settings.LastUpdateCheckUtc,
                checkedAt))
        {
            return;
        }

        settings.LastUpdateCheckUtc = checkedAt;
        MarkSettingsDirty();
        try
        {
            var installedVersion = typeof(MainWindow).Assembly.GetName().Version ?? new Version();
            var available = await updateChecker.CheckAsync(
                installedVersion,
                UpdatePlatform.WindowsX64);
            await SaveSettingsIfDirtyAsync();
            if (available is null)
            {
                return;
            }

            var prompt = new UpdatePromptWindow(installedVersion, available.LatestVersion)
            {
                Owner = this,
            };
            prompt.ShowDialog();
            if (prompt.Choice == UpdatePromptChoice.NeverAskAgain)
            {
                settings.DisableUpdateChecks = true;
                MarkSettingsDirty();
                await SaveSettingsIfDirtyAsync();
                return;
            }

            if (prompt.Choice == UpdatePromptChoice.Update)
            {
                Process.Start(new ProcessStartInfo(available.ReleasePage.AbsoluteUri)
                {
                    UseShellExecute = true,
                });
            }
        }
        catch (Exception)
        {
            // Update checks are optional and must never interrupt app startup.
        }
    }

    private async void StartButton_OnClick(object sender, RoutedEventArgs eventArgs)
    {
        if (operationInProgress || AdapterSelector.SelectedItem is not AdapterProfile selected)
        {
            return;
        }

        operationInProgress = true;
        UpdateButtons();
        SetStatus("Starting packet capture…", null);
        try
        {
            ClearObservedActivity();
            ApplyAllSavedRules();
            UpdateKnownDeviceHints();
            await engine.StartAsync(selected, CancellationToken.None);
            controlStartedAt = DateTimeOffset.UtcNow;
            TrafficChart.Samples = trafficHistory.Samples;
            RefreshDevices(null, EventArgs.Empty);
            await SaveSettingsIfDirtyAsync();
            SetStatus("Control active", true);
            refreshTimer.Start();
        }
        catch (Exception exception)
        {
            EngineDiagnostics.Write("Start control command failed", exception);
            var detailsPath = EngineDiagnostics.LogPath;
            SetStatus($"{exception.Message}  |  Details: {detailsPath}", false);
            MessageBox.Show(
                $"{exception.Message}\n\nDiagnostic details were saved to:\n{detailsPath}",
                "Could not start LAN control",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
        finally
        {
            operationInProgress = false;
            UpdateButtons();
        }
    }

    private async void StopButton_OnClick(object sender, RoutedEventArgs eventArgs)
    {
        await StopEngineAsync();
    }

    private async void ScanButton_OnClick(object sender, RoutedEventArgs eventArgs)
    {
        if (operationInProgress || !engine.IsRunning)
        {
            return;
        }

        operationInProgress = true;
        UpdateButtons();
        try
        {
            SetStatus("Sending a full /24 ARP sweep…", null);
            UpdateKnownDeviceHints();
            var result = await engine.RefreshNeighborsAsync();
            RefreshDevices(null, EventArgs.Empty);
            await SaveSettingsIfDirtyAsync();
            SetStatus("Control active", true);
            DetailStatusText.Text = result.StatusMessage;
        }
        catch (Exception exception)
        {
            SetStatus(exception.Message, false);
        }
        finally
        {
            operationInProgress = false;
            UpdateButtons();
        }
    }

    private void ClearActivityButton_OnClick(object sender, RoutedEventArgs eventArgs)
    {
        ClearObservedActivity();
        DetailStatusText.Text = "Website activity cleared from this session.";
    }

    private void ClearObservedActivity()
    {
        websiteActivityIndex.Clear();
        WebsiteActivity.Clear();
        websiteActivityGroupIndex.Clear();
        DeviceActivityGroups.Clear();
        RefreshWebsiteActivityState();
    }

    private void Engine_OnDeviceDomainObserved(
        object? sender,
        DeviceDomainObservedEventArgs eventArgs)
    {
        _ = Dispatcher.BeginInvoke(
            () => ObserveWebsiteActivity(eventArgs),
            DispatcherPriority.Background);
    }

    private void ObserveWebsiteActivity(DeviceDomainObservedEventArgs eventArgs)
    {
        var macKey = TrafficPolicy.NormalizeMac(eventArgs.MacAddress.ToString());
        var deviceName = deviceIndex.TryGetValue(macKey, out var device)
            ? device.DisplayName
            : $"Device {FormatMac(macKey)}";
        var ipAddress = device?.IpAddress ?? "-";
        var group = GetOrCreateWebsiteActivityGroup(macKey, deviceName, ipAddress);
        var domainKey = $"{macKey}|{eventArgs.Observation.Domain}";
        if (websiteActivityIndex.TryGetValue(domainKey, out var existing))
        {
            existing.Observe(
                deviceName,
                ipAddress,
                eventArgs.Observation.Source,
                eventArgs.ObservedAt);
            existing.SetBlocked(
                eventArgs.Blocked || policy.ShouldBlockDomain(macKey, existing.Domain));
            group.TouchDomain(existing);
        }
        else
        {
            var activity = new DeviceActivityViewModel(
                macKey,
                deviceName,
                ipAddress,
                eventArgs.Observation.Domain,
                eventArgs.Observation.Source,
                eventArgs.ObservedAt);
            activity.SetBlocked(
                eventArgs.Blocked || policy.ShouldBlockDomain(macKey, activity.Domain));
            websiteActivityIndex[domainKey] = activity;
            WebsiteActivity.Add(activity);
            group.AddDomain(activity);
        }

        while (WebsiteActivity.Count > MaxWebsiteActivityRows)
        {
            var oldest = WebsiteActivity.MinBy(activity => activity.LastSeen);
            if (oldest is null)
            {
                break;
            }

            WebsiteActivity.Remove(oldest);
            websiteActivityIndex.Remove($"{oldest.MacKey}|{oldest.Domain}");
            if (websiteActivityGroupIndex.TryGetValue(oldest.MacKey, out var oldestGroup))
            {
                oldestGroup.RemoveDomain(oldest);
            }
        }

        CollectionViewSource.GetDefaultView(WebsiteActivity).Refresh();
        RefreshWebsiteActivityState();
    }

    private async void BlockVisitedDomainButton_OnClick(
        object sender,
        RoutedEventArgs eventArgs)
    {
        if (sender is Button { Tag: DeviceActivityViewModel activity })
        {
            await AddDomainBlockAsync(activity.MacKey, activity.Domain);
        }
    }

    private async void AddDomainRuleButton_OnClick(object sender, RoutedEventArgs eventArgs)
    {
        if (DomainRuleDeviceSelector.SelectedItem is not DeviceViewModel { CanControl: true } device)
        {
            DomainRuleValidationText.Text = "Choose a connected device.";
            DomainRuleValidationText.Visibility = Visibility.Visible;
            return;
        }

        string domain;
        try
        {
            domain = TrafficPolicy.NormalizeDomain(DomainRuleInput.Text);
        }
        catch (FormatException exception)
        {
            DomainRuleValidationText.Text = exception.Message;
            DomainRuleValidationText.Visibility = Visibility.Visible;
            DomainRuleInput.Focus();
            return;
        }

        DomainRuleValidationText.Visibility = Visibility.Collapsed;
        await AddDomainBlockAsync(device.MacKey, domain);
        DomainRuleInput.Clear();
    }

    private async void ApplyDomainPresetButton_OnClick(object sender, RoutedEventArgs eventArgs)
    {
        if (DomainPresetDeviceSelector.SelectedItem is not DeviceViewModel { CanControl: true } device)
        {
            DomainPresetValidationText.Text = "Choose a connected device.";
            DomainPresetValidationText.Visibility = Visibility.Visible;
            return;
        }

        if (DomainPresetSelector.SelectedItem is not DomainBlockPreset preset)
        {
            DomainPresetValidationText.Text = "Choose an app preset.";
            DomainPresetValidationText.Visibility = Visibility.Visible;
            return;
        }

        DomainPresetValidationText.Visibility = Visibility.Collapsed;
        var macKey = TrafficPolicy.NormalizeMac(device.MacKey);
        if (!settings.AppliedDomainPresets.TryGetValue(macKey, out var appliedPresets))
        {
            appliedPresets = [];
            settings.AppliedDomainPresets[macKey] = appliedPresets;
        }

        if (!appliedPresets.Contains(preset.Name, StringComparer.OrdinalIgnoreCase))
        {
            appliedPresets.Add(preset.Name);
            appliedPresets.Sort(StringComparer.OrdinalIgnoreCase);
        }

        await AddDomainBlocksAsync(
            macKey,
            preset.Domains,
            $"Applied the {preset.Name} preset to {device.DisplayName}. " +
            "Reconnect the app so existing sessions close.");
    }

    private async void RemoveDomainRuleButton_OnClick(object sender, RoutedEventArgs eventArgs)
    {
        if (sender is Button { Tag: DomainRuleViewModel rule })
        {
            await RemoveDomainBlockAsync(rule);
        }
    }

    private async void RemoveDomainPresetButton_OnClick(object sender, RoutedEventArgs eventArgs)
    {
        if (sender is Button { Tag: DomainPresetRuleViewModel preset })
        {
            await RemoveDomainPresetAsync(preset);
        }
    }

    private async Task AddDomainBlockAsync(string macAddress, string domain)
    {
        var normalizedDomain = TrafficPolicy.NormalizeDomain(domain);
        await AddDomainBlocksAsync(
            macAddress,
            [normalizedDomain],
            $"Blocked {normalizedDomain} for {ResolveDeviceName(TrafficPolicy.NormalizeMac(macAddress))}. " +
            "New connections are filtered immediately.");
    }

    private async Task AddDomainBlocksAsync(
        string macAddress,
        IEnumerable<string> requestedDomains,
        string status)
    {
        var macKey = TrafficPolicy.NormalizeMac(macAddress);
        if (!settings.BlockedDomains.TryGetValue(macKey, out var domains))
        {
            domains = [];
            settings.BlockedDomains[macKey] = domains;
        }

        foreach (var requested in requestedDomains)
        {
            var normalized = TrafficPolicy.NormalizeDomain(requested);
            if (!domains.Contains(normalized, StringComparer.OrdinalIgnoreCase))
            {
                domains.Add(normalized);
            }
        }

        domains.Sort(StringComparer.OrdinalIgnoreCase);
        await engine.ApplyBlockedDomainsAsync(macKey, domains);
        RebuildDomainRulePresentation();
        RefreshBlockedActivityState();
        await SaveDomainRulesAsync(status);
    }

    private async Task RemoveDomainBlockAsync(DomainRuleViewModel rule)
    {
        if (settings.BlockedDomains.TryGetValue(rule.MacKey, out var domains))
        {
            domains.RemoveAll(domain =>
                domain.Equals(rule.Domain, StringComparison.OrdinalIgnoreCase));
            if (domains.Count == 0)
            {
                settings.BlockedDomains.Remove(rule.MacKey);
            }
        }

        await engine.ApplyBlockedDomainsAsync(
            rule.MacKey,
            settings.BlockedDomains.TryGetValue(rule.MacKey, out var remaining)
                ? remaining
                : []);
        RebuildDomainRulePresentation();
        RefreshBlockedActivityState();
        await SaveDomainRulesAsync($"Unblocked {rule.Domain} for {rule.DeviceName}.");
    }

    private async Task RemoveDomainPresetAsync(DomainPresetRuleViewModel preset)
    {
        if (settings.AppliedDomainPresets.TryGetValue(preset.MacKey, out var appliedPresets))
        {
            appliedPresets.RemoveAll(name =>
                name.Equals(preset.PresetName, StringComparison.OrdinalIgnoreCase));
            if (appliedPresets.Count == 0)
            {
                settings.AppliedDomainPresets.Remove(preset.MacKey);
            }
        }

        var domainsStillClaimed = settings.AppliedDomainPresets
            .GetValueOrDefault(preset.MacKey, [])
            .SelectMany(name => DomainBlockPresetCatalog.All
                .Where(candidate => candidate.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                .SelectMany(candidate => candidate.Domains))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (settings.BlockedDomains.TryGetValue(preset.MacKey, out var blockedDomains))
        {
            blockedDomains.RemoveAll(domain =>
                preset.Domains.Contains(domain, StringComparer.OrdinalIgnoreCase) &&
                !domainsStillClaimed.Contains(domain));
            if (blockedDomains.Count == 0)
            {
                settings.BlockedDomains.Remove(preset.MacKey);
            }
        }

        await engine.ApplyBlockedDomainsAsync(
            preset.MacKey,
            settings.BlockedDomains.GetValueOrDefault(preset.MacKey, []));
        RebuildDomainRulePresentation();
        RefreshBlockedActivityState();
        await SaveDomainRulesAsync($"Removed the {preset.PresetName} preset from {preset.DeviceName}.");
    }

    private async Task SaveDomainRulesAsync(string status)
    {
        try
        {
            MarkSettingsDirty();
            await SaveSettingsIfDirtyAsync();
            RefreshDomainRulesState();
            DetailStatusText.Text = status;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            DetailStatusText.Text = exception.Message;
        }
    }

    private void LoadDomainRulesFromSettings()
    {
        foreach (var pair in settings.BlockedDomains)
        {
            policy.SetBlockedDomains(pair.Key, pair.Value);
        }

        RebuildDomainRulePresentation();
        RefreshBlockedActivityState();
        RefreshDomainRulesState();
    }

    private void RebuildDomainRulePresentation()
    {
        DomainPresetRules.Clear();
        DomainRules.Clear();
        foreach (var pair in settings.BlockedDomains)
        {
            var presentation = DomainRulePresentationBuilder.Build(
                pair.Key,
                ResolveDeviceName(pair.Key),
                pair.Value,
                settings.AppliedDomainPresets.GetValueOrDefault(pair.Key, []));
            foreach (var preset in presentation.Presets)
            {
                DomainPresetRules.Add(preset);
            }

            foreach (var rule in presentation.IndividualRules)
            {
                DomainRules.Add(rule);
            }
        }
    }

    private string ResolveDeviceName(string macKey)
    {
        if (deviceIndex.TryGetValue(macKey, out var device))
        {
            return device.DisplayName;
        }

        if (settings.Devices.TryGetValue(macKey, out var preferences))
        {
            if (!string.IsNullOrWhiteSpace(preferences.Alias))
            {
                return preferences.Alias;
            }

            if (!string.IsNullOrWhiteSpace(preferences.LearnedHostName))
            {
                return preferences.LearnedHostName;
            }
        }

        return $"Device {FormatMac(macKey)}";
    }

    private void RefreshBlockedActivityState()
    {
        foreach (var activity in WebsiteActivity)
        {
            activity.SetBlocked(policy.ShouldBlockDomain(activity.MacKey, activity.Domain));
        }
    }

    private void RefreshDomainRulesState()
    {
        DomainRulesEmptyState.Visibility = DomainRules.Count == 0 && DomainPresetRules.Count == 0
            ? Visibility.Visible
            : Visibility.Collapsed;
        var presetLabel = $"{DomainPresetRules.Count} preset{(DomainPresetRules.Count == 1 ? string.Empty : "s")}";
        var ruleLabel = $"{DomainRules.Count} rule{(DomainRules.Count == 1 ? string.Empty : "s")}";
        DomainRuleCountText.Text = $"{presetLabel}  •  {ruleLabel}";
        CollectionViewSource.GetDefaultView(DomainPresetRules).Refresh();
        CollectionViewSource.GetDefaultView(DomainRules).Refresh();
    }

    private void RefreshWebsiteActivityState()
    {
        WebsiteActivityEmptyState.Visibility = DeviceActivityGroups.Count == 0
            ? Visibility.Visible
            : Visibility.Collapsed;
        WebsiteActivityCountText.Text =
            $"{DeviceActivityGroups.Count} device{(DeviceActivityGroups.Count == 1 ? string.Empty : "s")}  •  " +
            $"{WebsiteActivity.Count} domain{(WebsiteActivity.Count == 1 ? string.Empty : "s")}";
    }

    private DeviceActivityGroupViewModel GetOrCreateWebsiteActivityGroup(
        string macKey,
        string deviceName,
        string ipAddress)
    {
        if (!websiteActivityGroupIndex.TryGetValue(macKey, out var group))
        {
            group = new DeviceActivityGroupViewModel(macKey, deviceName, ipAddress);
            websiteActivityGroupIndex[macKey] = group;
        }
        else
        {
            group.UpdateIdentity(deviceName, ipAddress);
        }

        if (!DeviceActivityGroups.Contains(group))
        {
            DeviceActivityGroups.Add(group);
        }

        return group;
    }

    private void SyncWebsiteActivityGroups()
    {
        var connectedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var device in Devices.Where(device => device.CanControl && device.IsOnline))
        {
            connectedKeys.Add(device.MacKey);
            _ = GetOrCreateWebsiteActivityGroup(
                device.MacKey,
                device.DisplayName,
                device.IpAddress);
        }

        foreach (var group in DeviceActivityGroups
                     .Where(group => !connectedKeys.Contains(group.MacKey))
                     .ToArray())
        {
            DeviceActivityGroups.Remove(group);
        }

        RefreshWebsiteActivityState();
    }

    private void SyncDomainRuleDevices()
    {
        var available = Devices
            .Where(device => device.CanControl && device.IsOnline)
            .ToArray();
        foreach (var stale in DomainRuleDevices
                     .Where(device => !available.Contains(device))
                     .ToArray())
        {
            DomainRuleDevices.Remove(stale);
        }

        foreach (var device in available)
        {
            if (!DomainRuleDevices.Contains(device))
            {
                DomainRuleDevices.Add(device);
            }

            foreach (var rule in DomainRules.Where(rule =>
                         rule.MacKey.Equals(device.MacKey, StringComparison.OrdinalIgnoreCase)))
            {
                rule.UpdateDeviceName(device.DisplayName);
            }

            foreach (var preset in DomainPresetRules.Where(preset =>
                         preset.MacKey.Equals(device.MacKey, StringComparison.OrdinalIgnoreCase)))
            {
                preset.UpdateDeviceName(device.DisplayName);
            }
        }

        if (DomainRuleDeviceSelector.SelectedItem is null && DomainRuleDevices.Count > 0)
        {
            DomainRuleDeviceSelector.SelectedIndex = 0;
        }

        if (DomainPresetDeviceSelector.SelectedItem is null && DomainRuleDevices.Count > 0)
        {
            DomainPresetDeviceSelector.SelectedIndex = 0;
        }

        CollectionViewSource.GetDefaultView(DomainRuleDevices).Refresh();
        CollectionViewSource.GetDefaultView(DomainPresetRules).Refresh();
        CollectionViewSource.GetDefaultView(DomainRules).Refresh();
    }

    private void AdapterSelector_OnSelectionChanged(object sender, SelectionChangedEventArgs eventArgs)
    {
        UpdateAdapterSummary();
        StartButton.IsEnabled = !operationInProgress &&
                                !engine.IsRunning &&
                                AdapterSelector.SelectedItem is AdapterProfile;
    }

    private async Task StopEngineAsync()
    {
        if (operationInProgress)
        {
            return;
        }

        operationInProgress = true;
        refreshTimer.Stop();
        UpdateButtons();
        SetStatus("Restoring normal ARP mappings…", null);
        try
        {
            await engine.StopAsync();
            RefreshDevices(null, EventArgs.Empty);
            await SaveSettingsIfDirtyAsync();
            await SaveUsageNowAsync();
            controlStartedAt = null;
            UptimeText.Text = "Idle";
            SetStatus("Stopped safely", null);
        }
        finally
        {
            operationInProgress = false;
            UpdateButtons();
        }
    }

    private void RefreshDevices(object? sender, EventArgs eventArgs)
    {
        var activeProfile = AdapterSelector.SelectedItem as AdapterProfile;
        var now = DateTimeOffset.UtcNow;
        if (activeProfile is not null)
        {
            var localMacKey = activeProfile.LocalMac.ToString();
            settings.Devices.TryGetValue(localMacKey, out var localPreferences);
            registry.Observe(
                activeProfile.LocalAddress,
                activeProfile.LocalMac,
                now,
                string.IsNullOrWhiteSpace(localPreferences?.Alias)
                    ? Dns.GetHostName()
                    : localPreferences.Alias);
        }

        var view = DeviceView;
        var editableView = view as IEditableCollectionView;
        var canMutateView = DeviceListRefreshPolicy.ShouldRefresh(
            Keyboard.FocusedElement is TextBox,
            editableView?.IsAddingNew == true,
            editableView?.IsEditingItem == true);
        var visibleKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var snapshot in registry.TakeSnapshot(now))
        {
            var isLocalDevice = activeProfile is not null &&
                                (snapshot.IpAddress.Equals(activeProfile.LocalAddress) ||
                                 snapshot.MacAddress.Equals(activeProfile.LocalMac));
            var isGateway = activeProfile is not null &&
                            snapshot.IpAddress.Equals(activeProfile.GatewayAddress);
            var isProtectedDevice = isLocalDevice || isGateway;
            var key = snapshot.MacAddress.ToString();
            settings.Devices.TryGetValue(key, out var preferences);
            var presence = isProtectedDevice
                ? DevicePresence.Online
                : DevicePresencePolicy.Classify(snapshot.LastSeen, now);
            if (presence == DevicePresence.Hidden)
            {
                continue;
            }

            visibleKeys.Add(key);
            if (!isProtectedDevice)
            {
                preferences ??= settings.Devices[key] = new DevicePreferences();
                var currentIp = snapshot.IpAddress.ToString();
                if (!string.Equals(preferences.LastKnownIp, currentIp, StringComparison.Ordinal))
                {
                    preferences.LastKnownIp = currentIp;
                    MarkSettingsDirty();
                }
            }

            if (!deviceIndex.TryGetValue(key, out var viewModel))
            {
                if (!canMutateView)
                {
                    continue;
                }

                viewModel = new DeviceViewModel(TrackDeviceRuleChangeAsync);
                viewModel.Initialize(
                    snapshot,
                    preferences,
                    isProtectedDevice,
                    isLocalDevice
                        ? "This computer · local traffic only"
                        : isGateway ? "Gateway — protected" : "Online",
                    isLocalDevice);
                deviceIndex[key] = viewModel;
                Devices.Add(viewModel);
            }
            else
            {
                viewModel.Update(snapshot, preferences?.Alias);
                viewModel.SetDeviceRole(
                    isProtectedDevice,
                    isLocalDevice
                        ? "This computer · local traffic only"
                        : isGateway ? "Gateway — protected" : "Online",
                    isLocalDevice);
            }

            viewModel.SetPresence(presence == DevicePresence.Online);
            viewModel.SetTodayUsage(policy.Usage.GetTotals(key, UsagePeriod.Today).TotalBytes);
        }

        if (canMutateView)
        {
            foreach (var stale in Devices
                         .Where(device => !visibleKeys.Contains(device.MacKey))
                         .ToArray())
            {
                deviceIndex.Remove(stale.MacKey);
                Devices.Remove(stale);
            }

            view.Refresh();
        }

        SyncWebsiteActivityGroups();
        SyncDomainRuleDevices();
        RefreshUsagePage();
        _ = SaveUsageIfDueAsync();
        RefreshDashboardSummary();
        RefreshDeviceListPresentation();
    }

    private void DeviceDetailsButton_OnClick(object sender, RoutedEventArgs eventArgs)
    {
        if (sender is not Button { DataContext: DeviceViewModel device })
        {
            return;
        }

        var details = new DeviceDetailsWindow(device)
        {
            Owner = this,
        };
        details.ShowDialog();
    }

    private bool FilterDevice(object item)
    {
        if (item is not DeviceViewModel device)
        {
            return false;
        }

        var query = DeviceSearchBox?.Text?.Trim();
        if (!string.IsNullOrWhiteSpace(query) &&
            !device.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase) &&
            !device.DeviceTypeLabel.Contains(query, StringComparison.OrdinalIgnoreCase) &&
            !device.IpAddress.Contains(query, StringComparison.OrdinalIgnoreCase) &&
            !device.MacAddress.Contains(query, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var filter = (DeviceFilterSelector?.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "all";
        return filter switch
        {
            "online" => device.IsOnline,
            "offline" => !device.IsOnline,
            "paused" => device.PauseInternet,
            "limited" => device.DownloadLimit > 0 || device.UploadLimit > 0,
            "mobile" => device.DeviceType is DeviceKind.Mobile or DeviceKind.Tablet,
            _ => true,
        };
    }

    private void DeviceSearchBox_OnTextChanged(object sender, TextChangedEventArgs eventArgs)
    {
        DeviceView?.Refresh();
        RefreshDeviceListPresentation();
    }

    private void DeviceFilters_OnChanged(object sender, SelectionChangedEventArgs eventArgs)
    {
        DeviceView?.Refresh();
        RefreshDeviceListPresentation();
    }

    private void DeviceSortSelector_OnChanged(object sender, SelectionChangedEventArgs eventArgs)
    {
        if (DeviceView is null)
        {
            return;
        }

        DeviceView.SortDescriptions.Clear();
        DeviceView.SortDescriptions.Add(
            new SortDescription(nameof(DeviceViewModel.IsProtected), ListSortDirection.Ascending));
        var sort = (DeviceSortSelector.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "name";
        var description = sort switch
        {
            "download" => new SortDescription(nameof(DeviceViewModel.DownloadBytesPerSecond), ListSortDirection.Descending),
            "upload" => new SortDescription(nameof(DeviceViewModel.UploadBytesPerSecond), ListSortDirection.Descending),
            "today" => new SortDescription(nameof(DeviceViewModel.TodayUsageBytes), ListSortDirection.Descending),
            _ => new SortDescription(nameof(DeviceViewModel.DisplayName), ListSortDirection.Ascending),
        };
        DeviceView.SortDescriptions.Add(description);
        DeviceView.Refresh();
        RefreshDeviceListPresentation();
    }

    private void RefreshDeviceListPresentation()
    {
        if (DeviceView is null || DeviceCountText is null || EmptyState is null || DeviceGrid is null)
        {
            return;
        }

        var visibleCount = DeviceView.Cast<object>().Count();
        var totalCount = Devices.Count;
        EmptyState.Visibility = visibleCount == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyStateTitle.Text = totalCount == 0 ? "No devices observed yet" : "No matching devices";
        EmptyStateDescription.Text = totalCount == 0
            ? "Choose an adapter and start control to observe this LAN."
            : "Change the search text or filters to see more devices.";
        DeviceCountText.Text = visibleCount == totalCount
            ? $"{totalCount} device{(totalCount == 1 ? string.Empty : "s")}"
            : $"{visibleCount} of {totalCount} devices";

        // Fit one to six rows naturally; keep a scrollable grid for larger networks.
        var visibleRows = Math.Clamp(visibleCount, 1, 6);
        DeviceGrid.Height = Math.Clamp(40 + (visibleRows * 62), 124, 412);
    }

    private Task TrackDeviceRuleChangeAsync(DeviceViewModel device) =>
        TrackPendingSettingsChange(OnDeviceRuleChangedAsync(device));

    private Task TrackUsageDeviceRenameAsync(DeviceUsageViewModel row, string newName) =>
        TrackPendingSettingsChange(OnUsageDeviceRenamedAsync(row, newName));

    private Task TrackPendingSettingsChange(Task task)
    {
        lock (pendingSettingsChangeSync)
        {
            pendingSettingsChanges.Add(task);
        }

        _ = task.ContinueWith(
            completed =>
            {
                lock (pendingSettingsChangeSync)
                {
                    pendingSettingsChanges.Remove(completed);
                    if (completed.IsFaulted)
                    {
                        pendingSettingsChangeFailure ??= completed.Exception?.GetBaseException();
                    }
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        return task;
    }

    private bool HasPendingSettingsChanges()
    {
        lock (pendingSettingsChangeSync)
        {
            return pendingSettingsChanges.Count > 0 || pendingSettingsChangeFailure is not null;
        }
    }

    private async Task FlushPendingSettingsChangesAsync()
    {
        while (true)
        {
            Task[] pending;
            Exception? failure = null;
            lock (pendingSettingsChangeSync)
            {
                pending = pendingSettingsChanges.ToArray();
                if (pending.Length == 0)
                {
                    failure = pendingSettingsChangeFailure;
                    pendingSettingsChangeFailure = null;
                }
            }

            if (pending.Length == 0)
            {
                if (failure is not null)
                {
                    throw new InvalidOperationException(
                        "A device settings update did not complete successfully.",
                        failure);
                }

                return;
            }

            await Task.WhenAll(pending);
        }
    }

    private void MarkSettingsDirty()
    {
        settingsDirty = true;
        settingsRevision++;
    }

    private async Task OnDeviceRuleChangedAsync(DeviceViewModel device)
    {
        if (!device.CanControl)
        {
            var protectedPreferences = settings.Devices.TryGetValue(device.MacKey, out var saved)
                ? saved
                : settings.Devices[device.MacKey] = new DevicePreferences();
            if (!string.Equals(protectedPreferences.Alias, device.Alias, StringComparison.Ordinal))
            {
                protectedPreferences.Alias = device.Alias;
                MarkSettingsDirty();
                try
                {
                    await SaveSettingsIfDirtyAsync();
                    await Dispatcher.InvokeAsync(
                        () => DetailStatusText.Text = $"Device renamed to {device.DisplayName}.");
                }
                catch (Exception exception) when (
                    exception is IOException or UnauthorizedAccessException or InvalidOperationException)
                {
                    await Dispatcher.InvokeAsync(() => DetailStatusText.Text = exception.Message);
                }
            }

            return;
        }

        var preferences = settings.Devices.TryGetValue(device.MacKey, out var existing)
            ? existing
            : settings.Devices[device.MacKey] = new DevicePreferences();
        var rule = new TrafficRule(
                device.PauseInternet,
                device.DownloadLimit,
                device.UploadLimit)
            .ForForwardingMode();
        var downloadLimitEnabled = rule.DownloadKiloBytesPerSecond > 0;
        var uploadLimitEnabled = rule.UploadKiloBytesPerSecond > 0;
        var ruleChanged =
            preferences.DownloadLimitEnabled != downloadLimitEnabled ||
            preferences.UploadLimitEnabled != uploadLimitEnabled ||
            preferences.DownloadKiloBytesPerSecond != rule.DownloadKiloBytesPerSecond ||
            preferences.UploadKiloBytesPerSecond != rule.UploadKiloBytesPerSecond ||
            preferences.PauseInternet != rule.PauseInternet;
        var aliasChanged = !string.Equals(
            preferences.Alias,
            device.Alias,
            StringComparison.Ordinal);
        preferences.DownloadLimitEnabled = downloadLimitEnabled;
        preferences.UploadLimitEnabled = uploadLimitEnabled;
        preferences.DownloadKiloBytesPerSecond = rule.DownloadKiloBytesPerSecond;
        preferences.UploadKiloBytesPerSecond = rule.UploadKiloBytesPerSecond;
        preferences.PauseInternet = rule.PauseInternet;
        preferences.Alias = device.Alias;
        MarkSettingsDirty();

        try
        {
            if (ruleChanged)
            {
                await engine.ApplyRuleAsync(device.MacKey, rule);
            }

            await SaveSettingsIfDirtyAsync();
            await Dispatcher.InvokeAsync(
                () =>
                {
                    var downloadCap = FormatSpeedCap(rule.DownloadKiloBytesPerSecond);
                    var uploadCap = FormatSpeedCap(rule.UploadKiloBytesPerSecond);
                    DetailStatusText.Text =
                        aliasChanged && !ruleChanged
                            ? $"Device renamed to {device.DisplayName}."
                            : engine.IsRunning
                                ? $"Applied to {device.DisplayName}: download {downloadCap}, upload {uploadCap}."
                                : $"Saved for {device.DisplayName}: download {downloadCap}, upload {uploadCap}. Starts when control starts.";
                    RefreshDashboardSummary(addTrafficSample: false);
                });
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            await Dispatcher.InvokeAsync(() => DetailStatusText.Text = exception.Message);
        }
    }

    private static string FormatSpeedCap(int kiloBytesPerSecond) =>
        kiloBytesPerSecond <= 0
            ? "unlimited"
            : $"{kiloBytesPerSecond / 125D:0.###} Mbps";

    private void ApplyAllSavedRules()
    {
        foreach (var pair in settings.Devices)
        {
            policy.SetRule(
                pair.Key,
                new TrafficRule(
                    pair.Value.PauseInternet,
                    pair.Value.DownloadLimitEnabled ? pair.Value.DownloadKiloBytesPerSecond : 0,
                    pair.Value.UploadLimitEnabled ? pair.Value.UploadKiloBytesPerSecond : 0)
                    .ForForwardingMode());
        }

        ApplyAllSavedQuotas();

        foreach (var pair in settings.BlockedDomains)
        {
            policy.SetBlockedDomains(pair.Key, pair.Value);
        }
    }

    private void ApplyAllSavedQuotas()
    {
        foreach (var pair in settings.Devices)
        {
            policy.SetQuota(pair.Key, pair.Value.ToQuotaRule());
        }
    }

    private async Task InitializeUsageAsync()
    {
        policy.Usage.SetCalendar(new UsageCalendar(settings.WeekStartsOn, settings.MonthlyResetDay));
        await usageStore.LoadAsync(policy.Usage);
        ApplyAllSavedQuotas();

        loadingUsageSettings = true;
        try
        {
            UsageWeekStartSelector.ItemsSource = new[]
            {
                DayOfWeek.Saturday,
                DayOfWeek.Sunday,
                DayOfWeek.Monday,
                DayOfWeek.Tuesday,
                DayOfWeek.Wednesday,
                DayOfWeek.Thursday,
                DayOfWeek.Friday,
            };
            UsageWeekStartSelector.SelectedItem = settings.WeekStartsOn;
            UsageResetDaySelector.ItemsSource = Enumerable.Range(1, 28).ToArray();
            UsageResetDaySelector.SelectedItem = settings.MonthlyResetDay;
            TrackAllDeviceUsageCheckBox.IsChecked = settings.TrackAllDeviceUsage;
        }
        finally
        {
            loadingUsageSettings = false;
        }

        UsageChartChoices.Add(allDevicesChoice);
        UsageChartDeviceSelector.SelectedIndex = 0;
        RefreshUsagePage();
    }

    private void UsageSettings_OnChanged(object sender, SelectionChangedEventArgs eventArgs)
    {
        if (loadingUsageSettings ||
            UsageWeekStartSelector.SelectedItem is not DayOfWeek weekStart ||
            UsageResetDaySelector.SelectedItem is not int resetDay)
        {
            return;
        }

        settings.WeekStartsOn = weekStart;
        settings.MonthlyResetDay = resetDay;
        MarkSettingsDirty();
        policy.Usage.SetCalendar(new UsageCalendar(weekStart, resetDay));
        RefreshUsagePage();
        _ = TrackPendingSettingsChange(SaveSettingsQuietlyAsync());
    }

    private async Task SaveSettingsQuietlyAsync()
    {
        try
        {
            await SaveSettingsIfDirtyAsync();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            DetailStatusText.Text = exception.Message;
        }
    }

    private void TrackAllDeviceUsage_OnChanged(object sender, RoutedEventArgs eventArgs)
    {
        if (loadingUsageSettings || TrackAllDeviceUsageCheckBox.IsChecked is not bool enabled ||
            settings.TrackAllDeviceUsage == enabled)
        {
            return;
        }

        settings.TrackAllDeviceUsage = enabled;
        MarkSettingsDirty();
        _ = TrackPendingSettingsChange(ApplyDeviceUsageTrackingModeAsync(enabled));
    }

    private async Task ApplyDeviceUsageTrackingModeAsync(bool enabled)
    {
        try
        {
            await engine.SetTrackAllDeviceUsageAsync(enabled);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            settings.TrackAllDeviceUsage = !enabled;
            loadingUsageSettings = true;
            TrackAllDeviceUsageCheckBox.IsChecked = !enabled;
            loadingUsageSettings = false;
            MarkSettingsDirty();
            await SaveSettingsQuietlyAsync();
            DetailStatusText.Text = $"Could not apply the monitoring mode: {exception.Message}";
            return;
        }

        try
        {
            await SaveSettingsIfDirtyAsync();
            DetailStatusText.Text = enabled
                ? "Whole-network usage tracking enabled. All client traffic now passes through this PC."
                : "Whole-network tracking disabled. Only devices with active limits, quotas, pause or domain rules are intercepted.";
            RefreshUsagePage();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            DetailStatusText.Text = $"Monitoring mode applied, but saving the preference failed: {exception.Message}";
        }
    }

    private void UsageChart_OnSelectionChanged(object sender, SelectionChangedEventArgs eventArgs)
    {
        RefreshUsageChart();
    }

    private async Task OnUsageQuotaChangedAsync(DeviceUsageViewModel row)
    {
        if (row.IsLocalDevice)
        {
            return;
        }

        var preferences = settings.Devices.TryGetValue(row.MacKey, out var existing)
            ? existing
            : settings.Devices[row.MacKey] = new DevicePreferences();
        preferences.DailyQuotaGb = row.DailyQuotaGb;
        preferences.WeeklyQuotaGb = row.WeeklyQuotaGb;
        preferences.MonthlyQuotaGb = row.MonthlyQuotaGb;
        preferences.QuotaAction = row.Action;
        preferences.QuotaThrottleKiloBytesPerSecond = row.ThrottleKiloBytesPerSecond;
        try
        {
            await engine.ApplyQuotaAsync(row.MacKey, preferences.ToQuotaRule());
            row.Update(policy.Usage.GetProgress(row.MacKey));
            MarkSettingsDirty();
            await SaveSettingsIfDirtyAsync();
            DetailStatusText.Text = $"Quota saved for {row.DisplayName}.";
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            DetailStatusText.Text = exception.Message;
        }
    }

    private void SyncUsageRows()
    {
        var protectedKeys = new HashSet<string>(
            Devices.Where(device => device.IsProtected && !device.IsLocalDevice)
                .Select(device => device.MacKey),
            StringComparer.OrdinalIgnoreCase);
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var device in Devices.Where(device => device.CanControl || device.IsLocalDevice))
        {
            keys.Add(device.MacKey);
        }

        foreach (var key in policy.Usage.DeviceKeys)
        {
            keys.Add(key);
        }

        foreach (var key in settings.Devices.Keys)
        {
            keys.Add(key);
        }

        keys.ExceptWith(protectedKeys);

        // Never add or remove rows while the person is typing a quota into a cell.
        var canMutate = Keyboard.FocusedElement is not TextBox;
        if (canMutate)
        {
            foreach (var key in keys.Where(key => !usageRowIndex.ContainsKey(key)))
            {
                var row = new DeviceUsageViewModel(
                    key,
                    OnUsageQuotaChangedAsync,
                    TrackUsageDeviceRenameAsync);
                row.SetLocalDevice(
                    deviceIndex.TryGetValue(key, out var localDevice) &&
                    localDevice.IsLocalDevice);
                settings.Devices.TryGetValue(key, out var saved);
                row.LoadQuota(
                    saved?.DailyQuotaGb ?? 0,
                    saved?.WeeklyQuotaGb ?? 0,
                    saved?.MonthlyQuotaGb ?? 0,
                    saved?.QuotaAction ?? QuotaAction.Block,
                    saved?.QuotaThrottleKiloBytesPerSecond ?? 0);
                usageRowIndex[key] = row;
                UsageRows.Add(row);
                UsageChartChoices.Add(new UsageChartChoice(key, key));
            }

            foreach (var stale in usageRowIndex.Keys.Where(key => !keys.Contains(key)).ToArray())
            {
                UsageRows.Remove(usageRowIndex[stale]);
                usageRowIndex.Remove(stale);
                foreach (var choice in UsageChartChoices.Where(choice => choice.MacKey == stale).ToArray())
                {
                    UsageChartChoices.Remove(choice);
                }
            }

            if (UsageChartDeviceSelector.SelectedItem is null)
            {
                UsageChartDeviceSelector.SelectedIndex = 0;
            }
        }

        foreach (var pair in usageRowIndex)
        {
            deviceIndex.TryGetValue(pair.Key, out var currentDevice);
            pair.Value.SetLocalDevice(currentDevice?.IsLocalDevice == true);
        }

        // Do not rewrite names while the person is typing one.
        if (!canMutate)
        {
            return;
        }

        foreach (var pair in usageRowIndex)
        {
            settings.Devices.TryGetValue(pair.Key, out var saved);
            deviceIndex.TryGetValue(pair.Key, out var liveDevice);
            pair.Value.SetLocalDevice(liveDevice?.IsLocalDevice == true);
            var name = saved?.Alias
                       ?? liveDevice?.DisplayName
                       ?? saved?.LearnedHostName
                       ?? $"Device {FormatMac(pair.Key)[^5..]}";
            var ip = liveDevice?.IpAddress ?? saved?.LastKnownIp ?? string.Empty;
            pair.Value.SetIdentity(
                name,
                ip,
                FormatMac(pair.Key),
                liveDevice?.IsOnline == true);
            foreach (var choice in UsageChartChoices.Where(choice => choice.MacKey == pair.Key))
            {
                choice.Name = string.IsNullOrEmpty(ip) ? name : $"{name} ({ip})";
            }
        }
    }

    private async Task OnUsageDeviceRenamedAsync(DeviceUsageViewModel row, string newName)
    {
        // A live device already knows how to save its own alias.
        if (deviceIndex.TryGetValue(row.MacKey, out var live))
        {
            live.EditableName = newName;
            return;
        }

        var preferences = settings.Devices.TryGetValue(row.MacKey, out var existing)
            ? existing
            : settings.Devices[row.MacKey] = new DevicePreferences();
        preferences.Alias = newName;
        MarkSettingsDirty();
        await SaveSettingsQuietlyAsync();
    }

    private void RefreshUsagePage()
    {
        if (UsageSection is null)
        {
            return;
        }

        SyncUsageRows();
        var today = default(UsageTotals);
        var week = default(UsageTotals);
        var month = default(UsageTotals);
        foreach (var row in usageRowIndex.Values)
        {
            var progress = policy.Usage.GetProgress(row.MacKey);
            row.Update(progress);
            if (row.IsExceeded && notifiedQuotaDevices.Add(row.MacKey))
            {
                var message = $"{row.DisplayName}: {row.StatusText}.";
                DetailStatusText.Text = message;
                if (trayIcon is { Visible: true })
                {
                    trayIcon.ShowBalloonTip(
                        4500,
                        "SentryLAN — Data quota reached",
                        message,
                        System.Windows.Forms.ToolTipIcon.Warning);
                }
            }
            else if (!row.IsExceeded)
            {
                notifiedQuotaDevices.Remove(row.MacKey);
            }

            today += progress.Today;
            week += progress.Week;
            month += progress.Month;
        }

        UsageTodayTotalLabel.Text = settings.TrackAllDeviceUsage
            ? "TODAY, ALL DEVICES"
            : "TODAY, TRACKED DEVICES";
        UsageTodayTotalText.Text = UsageUnits.Format(today.TotalBytes);
        UsageWeekTotalText.Text = UsageUnits.Format(week.TotalBytes);
        UsageMonthTotalText.Text = UsageUnits.Format(month.TotalBytes);
        UsageCountText.Text = $"{UsageRows.Count} device{(UsageRows.Count == 1 ? string.Empty : "s")}";
        UsageEmptyText.Visibility = UsageRows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        RefreshUsageChart();
    }

    private void RefreshUsageChart()
    {
        if (UsageSection is null ||
            UsageSection.Visibility != Visibility.Visible ||
            UsageChartRangeSelector.SelectedItem is not ComboBoxItem { Tag: string tag } ||
            !int.TryParse(tag, out var days))
        {
            return;
        }

        var to = policy.Usage.Today;
        var from = to.AddDays(-(days - 1));
        UsageChart.Days = UsageChartDeviceSelector.SelectedItem is UsageChartChoice { MacKey: { } mac }
            ? policy.Usage.GetDaily(mac, from, to)
            : policy.Usage.GetDailyAllDevices(from, to);
    }

    private async Task SaveUsageIfDueAsync()
    {
        var now = DateTimeOffset.UtcNow;
        if (usageSaveInProgress || now - lastUsageSave < TimeSpan.FromSeconds(30))
        {
            return;
        }

        usageSaveInProgress = true;
        lastUsageSave = now;
        try
        {
            await usageStore.SaveIfChangedAsync(policy.Usage);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            DetailStatusText.Text = $"Could not save usage history: {exception.Message}";
        }
        finally
        {
            usageSaveInProgress = false;
        }
    }

    private async Task SaveUsageNowAsync()
    {
        try
        {
            await usageStore.SaveIfChangedAsync(policy.Usage);
            lastUsageSave = DateTimeOffset.UtcNow;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            DetailStatusText.Text = $"Could not save usage history: {exception.Message}";
        }
    }

    private void UpdateKnownDeviceHints()
    {
        engine.ReplaceKnownDeviceHints(KnownDeviceHintFactory.Build(settings));
        engine.ReplaceRejectedResolvedNames(
            KnownDeviceHintFactory.FindAmbiguousLearnedNames(settings));
    }

    private async Task SaveSettingsIfDirtyAsync()
    {
        if (!settingsDirty)
        {
            return;
        }

        await settingsSaveSync.WaitAsync();
        try
        {
            while (settingsDirty)
            {
                var revision = settingsRevision;
                await settingsStore.SaveAsync(settings);
                if (revision == settingsRevision)
                {
                    settingsDirty = false;
                }
            }
        }
        finally
        {
            settingsSaveSync.Release();
        }
    }

    private void Engine_OnStatusChanged(object? sender, string message)
    {
        _ = Dispatcher.InvokeAsync(() => DetailStatusText.Text = message);
    }

    private void Engine_OnStateChanged(
        object? sender,
        PcapEngineStateChangedEventArgs eventArgs)
    {
        _ = Dispatcher.InvokeAsync(() =>
        {
            ApplyEngineState(eventArgs.IsRunning);
            DetailStatusText.Text = eventArgs.StatusMessage;
        });
    }

    private void ApplyEngineState(bool isRunning)
    {
        if (isRunning)
        {
            controlStartedAt ??= DateTimeOffset.UtcNow;
            refreshTimer.Start();
            TopStatusText.Text = "Active";
            StatusDot.Fill = new SolidColorBrush(Color.FromRgb(104, 192, 138));
        }
        else
        {
            refreshTimer.Stop();
            controlStartedAt = null;
            UptimeText.Text = "Idle";
            TopStatusText.Text = "Idle";
            StatusDot.Fill = new SolidColorBrush(Color.FromRgb(168, 144, 149));
        }

        UpdateButtons();
        RefreshDashboardSummary(addTrafficSample: false);
    }

    private void Engine_OnDeviceIdentityLearned(
        object? sender,
        DeviceIdentityLearnedEventArgs eventArgs)
    {
        _ = Dispatcher
            .InvokeAsync(() =>
                TrackPendingSettingsChange(PersistLearnedIdentityAsync(eventArgs)))
            .Task
            .Unwrap();
    }

    private async Task PersistLearnedIdentityAsync(
        DeviceIdentityLearnedEventArgs eventArgs)
    {
        await identitySaveSync.WaitAsync();
        try
        {
            var lastKnownIp = registry.Peek()
                .FirstOrDefault(device => device.MacAddress.Equals(eventArgs.MacAddress))?
                .IpAddress
                .ToString();
            var identity = DeviceIdentityTracker.Learn(
                settings,
                eventArgs.MacAddress.ToString(),
                eventArgs.HostName,
                lastKnownIp,
                key => deviceIndex.TryGetValue(key, out var known) && known.IsOnline);
            if (identity.PreviousMacKey is not null)
            {
                policy.RemoveRule(identity.PreviousMacKey);

                // The device changed its private MAC: keep its usage history and quota,
                // otherwise rotating the MAC would reset the allowance.
                policy.Usage.MoveDevice(identity.PreviousMacKey, identity.MacKey);
                policy.SetQuota(identity.MacKey, identity.Preferences.ToQuotaRule());
            }

            var rule = new TrafficRule(
                    identity.Preferences.PauseInternet,
                    identity.Preferences.DownloadLimitEnabled
                        ? identity.Preferences.DownloadKiloBytesPerSecond
                        : 0,
                    identity.Preferences.UploadLimitEnabled
                        ? identity.Preferences.UploadKiloBytesPerSecond
                        : 0)
                .ForForwardingMode();
            await engine.ApplyRuleAsync(identity.MacKey, rule);
            UpdateKnownDeviceHints();
            MarkSettingsDirty();
            await SaveSettingsIfDirtyAsync();
            DetailStatusText.Text = identity.PreviousMacKey is null
                ? $"Remembered {eventArgs.HostName}."
                : $"Recognized {eventArgs.HostName} after its private MAC changed.";
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            DetailStatusText.Text = exception.Message;
        }
        finally
        {
            identitySaveSync.Release();
        }
    }

    private async void MainWindow_OnClosing(object? sender, CancelEventArgs eventArgs)
    {
        if (closeAfterStop)
        {
            return;
        }

        if (!exitRequested)
        {
            eventArgs.Cancel = true;
            MinimizeToTray();
            return;
        }

        if (Keyboard.FocusedElement is TextBox editor)
        {
            editor.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
        }

        if (!engine.IsRunning && !settingsDirty && !HasPendingSettingsChanges())
        {
            return;
        }

        eventArgs.Cancel = true;
        if (closingInProgress)
        {
            return;
        }

        if (operationInProgress)
        {
            DetailStatusText.Text = "Wait for the current network operation to finish before closing.";
            return;
        }

        closingInProgress = true;
        IsEnabled = false;
        try
        {
            if (engine.IsRunning)
            {
                await StopEngineAsync();
            }

            await engine.DisposeAsync();
            await FlushPendingSettingsChangesAsync();
            await SaveSettingsIfDirtyAsync();
            await SaveUsageNowAsync();

            closeAfterStop = true;
            Close();
        }
        catch (Exception exception)
        {
            closingInProgress = false;
            IsEnabled = true;
            DetailStatusText.Text = $"Could not finish saving settings: {exception.Message}";
            MessageBox.Show(
                this,
                "SentryLAN Control could not finish saving your device settings. The window was kept open so you can retry.",
                "Settings were not fully saved",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }

    private void DeviceNameEditor_OnLostFocus(object sender, RoutedEventArgs eventArgs)
    {
        if (sender is TextBox editor)
        {
            editor.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
        }
    }

    private void LimitStepButton_OnClick(object sender, RoutedEventArgs eventArgs)
    {
        if (sender is not System.Windows.Controls.Primitives.ButtonBase button ||
            button.Tag is not string action ||
            button.DataContext is not DeviceViewModel device ||
            !device.CanControl)
        {
            return;
        }

        var cell = FindAncestor<DataGridCell>(button);
        if (cell is not null && FindVisualChild<TextBox>(cell) is { } editor)
        {
            editor.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
        }

        switch (action)
        {
            case "DownloadUp":
                device.AdjustDownloadLimit(1);
                break;
            case "DownloadDown":
                device.AdjustDownloadLimit(-1);
                break;
            case "UploadUp":
                device.AdjustUploadLimit(1);
                break;
            case "UploadDown":
                device.AdjustUploadLimit(-1);
                break;
        }
    }

    private void QuotaStepButton_OnClick(object sender, RoutedEventArgs eventArgs)
    {
        if (sender is not System.Windows.Controls.Primitives.ButtonBase button ||
            button.Tag is not string action ||
            button.DataContext is not UsagePeriodViewModel period)
        {
            return;
        }

        if (FindAncestor<Grid>(button) is { } editorGrid &&
            FindVisualChild<TextBox>(editorGrid) is { } editor)
        {
            editor.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
        }

        period.AdjustQuota(action == "Up" ? 1 : -1);
    }

    private void QuotaThrottleStepButton_OnClick(object sender, RoutedEventArgs eventArgs)
    {
        if (sender is not System.Windows.Controls.Primitives.ButtonBase button ||
            button.Tag is not string action ||
            button.DataContext is not DeviceUsageViewModel device ||
            !device.CanEditQuota)
        {
            return;
        }

        if (FindAncestor<Grid>(button) is { } editorGrid &&
            FindVisualChild<TextBox>(editorGrid) is { } editor)
        {
            editor.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
        }

        device.AdjustThrottleSpeed(action == "Up" ? 1 : -1);
    }

    private static T? FindAncestor<T>(DependencyObject? node)
        where T : DependencyObject
    {
        for (; node is not null; node = GetParentNode(node))
        {
            if (node is T match)
            {
                return match;
            }
        }

        return null;
    }

    private static T? FindVisualChild<T>(DependencyObject parent)
        where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is T match)
            {
                return match;
            }

            if (FindVisualChild<T>(child) is { } nested)
            {
                return nested;
            }
        }

        return null;
    }

    private void UpdateButtons()
    {
        StartButton.IsEnabled = !operationInProgress &&
                                !engine.IsRunning &&
                                AdapterSelector.SelectedItem is AdapterProfile;
        StopButton.IsEnabled = !operationInProgress && engine.IsRunning;
        ScanButton.IsEnabled = !operationInProgress && engine.IsRunning;
        AdapterSelector.IsEnabled = !operationInProgress && !engine.IsRunning;
        StartButton.Visibility = engine.IsRunning ? Visibility.Collapsed : Visibility.Visible;
        ScanButton.Visibility = engine.IsRunning ? Visibility.Visible : Visibility.Collapsed;
        StopButton.Visibility = engine.IsRunning ? Visibility.Visible : Visibility.Collapsed;
    }

    private void MinimizeWindowButton_OnClick(object sender, RoutedEventArgs eventArgs)
    {
        WindowState = WindowState.Minimized;
    }

    private void MaximizeWindowButton_OnClick(object sender, RoutedEventArgs eventArgs)
    {
        WindowState = WindowState == WindowState.Maximized
            ? WindowState.Normal
            : WindowState.Maximized;
    }

    private void CloseWindowButton_OnClick(object sender, RoutedEventArgs eventArgs)
    {
        MinimizeToTray();
    }

    private void InitializeTrayIcon()
    {
        if (trayIcon is not null || trayIconUnavailable)
        {
            return;
        }

        try
        {
            var iconPath = Path.Combine(AppContext.BaseDirectory, "SentryLAN.ico");
            var icon = File.Exists(iconPath)
                ? new System.Drawing.Icon(iconPath)
                : (System.Drawing.Icon)System.Drawing.SystemIcons.Application.Clone();
            trayIconImage = icon;

            var contextMenu = new System.Windows.Forms.ContextMenuStrip();
            var openItem = new System.Windows.Forms.ToolStripMenuItem("Open SentryLAN Control");
            openItem.Click += (_, _) =>
                Dispatcher.BeginInvoke(new Action(RestoreFromTray));
            var exitItem = new System.Windows.Forms.ToolStripMenuItem("Exit");
            exitItem.Click += (_, _) =>
                Dispatcher.BeginInvoke(new Action(ExitFromTray));
            contextMenu.Items.Add(openItem);
            contextMenu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
            contextMenu.Items.Add(exitItem);

            var notifyIcon = new System.Windows.Forms.NotifyIcon
            {
                Icon = icon,
                Text = "SentryLAN Control - Running in background",
                ContextMenuStrip = contextMenu,
                Visible = true,
            };
            notifyIcon.MouseClick += (_, mouseEventArgs) =>
            {
                if (mouseEventArgs.Button == System.Windows.Forms.MouseButtons.Left)
                {
                    Dispatcher.BeginInvoke(new Action(RestoreFromTray));
                }
            };
            notifyIcon.DoubleClick += (_, _) =>
                Dispatcher.BeginInvoke(new Action(RestoreFromTray));
            trayIcon = notifyIcon;
        }
        catch (Exception exception)
        {
            trayIcon?.Dispose();
            trayIcon = null;
            trayIconImage?.Dispose();
            trayIconImage = null;
            trayIconUnavailable = true;
            DetailStatusText.Text = $"System tray icon is unavailable: {exception.Message}";
        }
    }

    private void MinimizeToTray()
    {
        if (IsLoaded)
        {
            InitializeTrayIcon();
            if (trayIcon is null)
            {
                // Keep a normal taskbar entry if Windows could not create the tray icon.
                ShowInTaskbar = true;
                WindowState = WindowState.Minimized;
                return;
            }
        }

        stateBeforeTray = WindowState == WindowState.Minimized
            ? WindowState.Normal
            : WindowState;
        ShowInTaskbar = false;
        WindowState = WindowState.Minimized;
        Hide();
    }

    private void RestoreFromTray()
    {
        ShowInTaskbar = true;
        if (!IsVisible)
        {
            Show();
        }

        WindowState = stateBeforeTray;
        Activate();
        Focus();
    }

    private void ExitFromTray()
    {
        exitRequested = true;
        RestoreFromTray();
        Close();
    }

    private void MainWindow_OnClosed(object? sender, EventArgs eventArgs)
    {
        if (trayIcon is not null)
        {
            trayIcon.Visible = false;
            trayIcon.Dispose();
            trayIcon = null;
        }

        trayIconImage?.Dispose();
        trayIconImage = null;
    }

    private void NavigationButton_OnClick(object sender, RoutedEventArgs eventArgs)
    {
        if (sender is not Button { Tag: string targetName } ||
            FindName(targetName) is not FrameworkElement target)
        {
            return;
        }

        SetVisiblePage(target);
        MainScrollViewer.ScrollToTop();
        if (target == OverviewSection)
        {
            target.BringIntoView();
        }

        if (target == AdapterStrip)
        {
            AdapterSelector.Focus();
        }
    }

    private void SetVisiblePage(FrameworkElement target)
    {
        var showOverview = target == OverviewSection;
        var overviewVisibility = showOverview ? Visibility.Visible : Visibility.Collapsed;
        OverviewSection.Visibility = overviewVisibility;
        AdapterStrip.Visibility = overviewVisibility;
        MetricsPanel.Visibility = overviewVisibility;
        ActivitySection.Visibility = overviewVisibility;
        DeviceSection.Visibility = overviewVisibility;
        WebsiteActivitySection.Visibility = target == WebsiteActivitySection
            ? Visibility.Visible
            : Visibility.Collapsed;
        DomainRulesSection.Visibility = target == DomainRulesSection
            ? Visibility.Visible
            : Visibility.Collapsed;
        UsageSection.Visibility = target == UsageSection
            ? Visibility.Visible
            : Visibility.Collapsed;
        if (target == UsageSection)
        {
            RefreshUsagePage();
        }
    }

    private void UpdateAdapterSummary()
    {
        if (AdapterSelector.SelectedItem is not AdapterProfile selected)
        {
            LocalIpText.Text = "-";
            GatewayIpText.Text = "-";
            return;
        }

        LocalIpText.Text = selected.LocalAddress.ToString();
        GatewayIpText.Text = selected.GatewayAddress.ToString();
    }

    private void RefreshDashboardSummary(bool addTrafficSample = true)
    {
        var summary = DashboardSummary.From(Devices);
        ConnectedDevicesMetric.Text = summary.ConnectedDevices.ToString();
        DownloadMetric.Text = DeviceViewModel.FormatRate(summary.DownloadBytesPerSecond);
        UploadMetric.Text = DeviceViewModel.FormatRate(summary.UploadBytesPerSecond);
        ActiveRulesMetric.Text = summary.ActiveRules.ToString();

        if (addTrafficSample && engine.IsRunning)
        {
            var sample = summary.ToTrafficSample(DateTimeOffset.UtcNow);
            if (trafficHistory.TryAdd(sample, TrafficSamplingProfile.Interval))
            {
                TrafficChart.Samples = trafficHistory.Samples;
                ChartDeviceSummaryText.Text = TrafficChartPresentation.BuildLatestSummary(sample);
            }
        }

        if (controlStartedAt is { } startedAt)
        {
            var elapsed = DateTimeOffset.UtcNow - startedAt;
            UptimeText.Text = $"Active {elapsed:hh\\:mm\\:ss}";
        }
    }

    private static string FormatMac(string macKey) =>
        string.Join(
            ":",
            Enumerable.Range(0, 6).Select(index => macKey.Substring(index * 2, 2)));

    private void SetStatus(string message, bool? active)
    {
        TopStatusText.Text = active switch
        {
            true => "Active",
            false => "Needs attention",
            null => engine.IsRunning ? "Working" : "Idle",
        };
        DetailStatusText.Text = message;
        StatusDot.Fill = new SolidColorBrush(
            active switch
            {
                true => Color.FromRgb(104, 192, 138),
                false => Color.FromRgb(240, 100, 115),
                null => Color.FromRgb(168, 144, 149),
            });
    }
}
