using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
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
    private static readonly HttpClient UpdateDownloadHttpClient = new()
    {
        Timeout = TimeSpan.FromMinutes(15),
    };
    private readonly DeviceRegistry registry = new();
    private readonly TrafficPolicy policy = new();
    private readonly SettingsStore settingsStore = new();
    private readonly UsageStore usageStore = new();
    private readonly SemaphoreSlim identitySaveSync = new(1, 1);
    private readonly Dictionary<string, DeviceUsageViewModel> usageRowIndex =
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
    private bool closeAfterStop;
    private bool settingsDirty;

    public string VersionText =>
        $"v{(typeof(MainWindow).Assembly.GetName().Version ?? new Version()).ToString(3)}";

    public MainWindow()
    {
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

        var view = CollectionViewSource.GetDefaultView(Devices);
        view.SortDescriptions.Add(
            new SortDescription(nameof(DeviceViewModel.IsProtected), ListSortDirection.Ascending));
        view.SortDescriptions.Add(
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
    }

    public ObservableCollection<DeviceViewModel> Devices { get; } = [];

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
        settings = await settingsStore.LoadAsync();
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
        try
        {
            var installedVersion = typeof(MainWindow).Assembly.GetName().Version ?? new Version();
            var available = await updateChecker.CheckAsync(
                installedVersion,
                UpdatePlatform.WindowsX64);
            await settingsStore.SaveAsync(settings);
            settingsDirty = false;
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
                await settingsStore.SaveAsync(settings);
                settingsDirty = false;
                return;
            }

            if (prompt.Choice == UpdatePromptChoice.Update)
            {
                try
                {
                    await DownloadAndInstallUpdateAsync(available);
                }
                catch (Exception exception)
                {
                    MessageBox.Show(
                        $"The update could not be downloaded or started. Your current version is unchanged.\n\n{exception.Message}",
                        "LANtern update",
                        MessageBoxButton.OK,
                        MessageBoxImage.Warning);
                }
            }
        }
        catch (Exception)
        {
            // Update checks are optional and must never interrupt app startup.
        }
    }

    private async Task DownloadAndInstallUpdateAsync(UpdateAvailability available)
    {
        ArgumentNullException.ThrowIfNull(available);

        if (available.AssetDownloadUri is null ||
            string.IsNullOrWhiteSpace(available.AssetName) ||
            string.IsNullOrWhiteSpace(available.Sha256))
        {
            Process.Start(new ProcessStartInfo(available.ReleasePage.AbsoluteUri)
            {
                UseShellExecute = true,
            });
            return;
        }

        const long maximumUpdateBytes = 512L * 1024 * 1024;
        var assetName = available.AssetName;
        if (!string.Equals(Path.GetFileName(assetName), assetName, StringComparison.Ordinal) ||
            !string.Equals(Path.GetExtension(assetName), ".msi", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("The official Windows update asset is not a valid MSI filename.");
        }

        var expectedHash = Convert.FromHexString(available.Sha256);
        if (expectedHash.Length != 32)
        {
            throw new InvalidOperationException("The update manifest contains an invalid SHA256 checksum.");
        }

        var updateDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "LANternControl",
            "Updates");
        Directory.CreateDirectory(updateDirectory);

        var installerPath = Path.Combine(updateDirectory, assetName);
        var temporaryPath = Path.Combine(updateDirectory, $"{assetName}.{Guid.NewGuid():N}.download");
        SetStatus($"Downloading LANtern v{available.LatestVersion.ToString(3)}…", null);

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, available.AssetDownloadUri);
            request.Headers.UserAgent.ParseAdd("LANtern-Usage-Pro");
            using var response = await UpdateDownloadHttpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead);
            response.EnsureSuccessStatusCode();

            if (response.Content.Headers.ContentLength is > maximumUpdateBytes)
            {
                throw new InvalidOperationException("The update file is larger than the allowed download limit.");
            }

            await using var source = await response.Content.ReadAsStreamAsync();
            await using (var destination = new FileStream(
                temporaryPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                81920,
                FileOptions.Asynchronous | FileOptions.WriteThrough))
            using (var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                var buffer = new byte[81920];
                long totalBytes = 0;
                while (true)
                {
                    var read = await source.ReadAsync(buffer.AsMemory(0, buffer.Length));
                    if (read == 0)
                    {
                        break;
                    }

                    totalBytes += read;
                    if (totalBytes > maximumUpdateBytes)
                    {
                        throw new InvalidOperationException("The update file exceeded the allowed download limit.");
                    }

                    hasher.AppendData(buffer, 0, read);
                    await destination.WriteAsync(buffer.AsMemory(0, read));
                }

                await destination.FlushAsync();
                var actualHash = hasher.GetHashAndReset();
                if (!CryptographicOperations.FixedTimeEquals(actualHash, expectedHash))
                {
                    throw new InvalidDataException("The downloaded update failed SHA256 verification and will not be installed.");
                }
            }

            File.Move(temporaryPath, installerPath, overwrite: true);
            SetStatus("Update verified. Restoring network control before installation…", null);

            if (engine.IsRunning)
            {
                await StopEngineAsync();
            }

            await engine.DisposeAsync();

            var installerProcess = Process.Start(new ProcessStartInfo("msiexec.exe")
            {
                Arguments = $"/i \"{installerPath}\" /passive /norestart",
                UseShellExecute = true,
                Verb = "runas",
            });
            if (installerProcess is null)
            {
                throw new InvalidOperationException("Windows Installer could not be started.");
            }

            closeAfterStop = true;
            Close();
        }
        catch
        {
            if (File.Exists(temporaryPath))
            {
                File.Delete(temporaryPath);
            }

            throw;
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
            SetStatus(exception.Message, false);
            MessageBox.Show(
                exception.Message,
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
        policy.SetBlockedDomains(macKey, domains);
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

        policy.SetBlockedDomains(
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

        policy.SetBlockedDomains(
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
            await settingsStore.SaveAsync(settings);
            settingsDirty = false;
            RefreshDomainRulesState();
            DetailStatusText.Text = status;
        }
        catch (IOException exception)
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
        var view = CollectionViewSource.GetDefaultView(Devices);
        var editableView = view as IEditableCollectionView;
        var canMutateView = DeviceListRefreshPolicy.ShouldRefresh(
            Keyboard.FocusedElement is TextBox,
            editableView?.IsAddingNew == true,
            editableView?.IsEditingItem == true);
        var visibleKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var snapshot in registry.TakeSnapshot(now))
        {
            if (activeProfile is not null &&
                (snapshot.IpAddress.Equals(activeProfile.LocalAddress) ||
                 snapshot.MacAddress.Equals(activeProfile.LocalMac)))
            {
                continue;
            }

            var key = snapshot.MacAddress.ToString();
            settings.Devices.TryGetValue(key, out var preferences);
            var isGateway = activeProfile is not null &&
                            snapshot.IpAddress.Equals(activeProfile.GatewayAddress);
            var presence = isGateway
                ? DevicePresence.Online
                : DevicePresencePolicy.Classify(snapshot.LastSeen, now);
            if (presence == DevicePresence.Hidden)
            {
                continue;
            }

            visibleKeys.Add(key);
            if (!isGateway)
            {
                preferences ??= settings.Devices[key] = new DevicePreferences();
                var currentIp = snapshot.IpAddress.ToString();
                if (!string.Equals(preferences.LastKnownIp, currentIp, StringComparison.Ordinal))
                {
                    preferences.LastKnownIp = currentIp;
                    settingsDirty = true;
                }
            }

            if (!deviceIndex.TryGetValue(key, out var viewModel))
            {
                if (!canMutateView)
                {
                    continue;
                }

                viewModel = new DeviceViewModel(OnDeviceRuleChangedAsync);
                viewModel.Initialize(
                    snapshot,
                    preferences,
                    isGateway,
                    isGateway ? "Gateway — protected" : "Online");
                deviceIndex[key] = viewModel;
                Devices.Add(viewModel);
            }
            else
            {
                viewModel.Update(snapshot, preferences?.Alias);
            }

            viewModel.SetPresence(presence == DevicePresence.Online);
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
        EmptyState.Visibility = Devices.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        DeviceCountText.Text = $"{Devices.Count} device{(Devices.Count == 1 ? string.Empty : "s")}";
    }

    private async Task OnDeviceRuleChangedAsync(DeviceViewModel device)
    {
        if (!device.CanControl)
        {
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
        var ruleChanged =
            preferences.DownloadKiloBytesPerSecond != rule.DownloadKiloBytesPerSecond ||
            preferences.UploadKiloBytesPerSecond != rule.UploadKiloBytesPerSecond ||
            preferences.PauseInternet != rule.PauseInternet;
        var aliasChanged = !string.Equals(
            preferences.Alias,
            device.Alias,
            StringComparison.Ordinal);
        preferences.DownloadKiloBytesPerSecond = rule.DownloadKiloBytesPerSecond;
        preferences.UploadKiloBytesPerSecond = rule.UploadKiloBytesPerSecond;
        preferences.PauseInternet = rule.PauseInternet;
        preferences.Alias = device.Alias;

        try
        {
            if (ruleChanged)
            {
                await engine.ApplyRuleAsync(device.MacKey, rule);
            }

            await settingsStore.SaveAsync(settings);
            settingsDirty = false;
            await Dispatcher.InvokeAsync(
                () =>
                {
                    DetailStatusText.Text =
                        aliasChanged && !ruleChanged
                            ? $"Device renamed to {device.DisplayName}."
                            : engine.IsRunning
                            ? $"Rule applied to {device.DisplayName}."
                            : $"Rule saved for {device.DisplayName}; it activates when control starts.";
                    RefreshDashboardSummary(addTrafficSample: false);
                });
        }
        catch (Exception exception) when (
            exception is IOException or InvalidOperationException)
        {
            await Dispatcher.InvokeAsync(() => DetailStatusText.Text = exception.Message);
        }
    }

    private void ApplyAllSavedRules()
    {
        foreach (var pair in settings.Devices)
        {
            policy.SetRule(
                pair.Key,
                new TrafficRule(
                    pair.Value.PauseInternet,
                    pair.Value.DownloadKiloBytesPerSecond,
                    pair.Value.UploadKiloBytesPerSecond)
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
        policy.Usage.SetCalendar(new UsageCalendar(weekStart, resetDay));
        RefreshUsagePage();
        _ = SaveSettingsQuietlyAsync();
    }

    private async Task SaveSettingsQuietlyAsync()
    {
        try
        {
            await settingsStore.SaveAsync(settings);
            settingsDirty = false;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            DetailStatusText.Text = exception.Message;
        }
    }

    private void UsageChart_OnSelectionChanged(object sender, SelectionChangedEventArgs eventArgs)
    {
        RefreshUsageChart();
    }

    private async Task OnUsageQuotaChangedAsync(DeviceUsageViewModel row)
    {
        var preferences = settings.Devices.TryGetValue(row.MacKey, out var existing)
            ? existing
            : settings.Devices[row.MacKey] = new DevicePreferences();
        preferences.DailyQuotaGb = row.DailyQuotaGb;
        preferences.WeeklyQuotaGb = row.WeeklyQuotaGb;
        preferences.MonthlyQuotaGb = row.MonthlyQuotaGb;
        preferences.QuotaAction = row.Action;
        preferences.QuotaThrottleKiloBytesPerSecond = row.ThrottleKiloBytesPerSecond;
        policy.SetQuota(row.MacKey, preferences.ToQuotaRule());
        row.Update(policy.Usage.GetProgress(row.MacKey));
        try
        {
            await settingsStore.SaveAsync(settings);
            settingsDirty = false;
            DetailStatusText.Text = $"Quota saved for {row.DisplayName}.";
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            DetailStatusText.Text = exception.Message;
        }
    }

    private void SyncUsageRows()
    {
        var protectedKeys = new HashSet<string>(
            Devices.Where(device => device.IsProtected).Select(device => device.MacKey),
            StringComparer.OrdinalIgnoreCase);
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var device in Devices.Where(device => device.CanControl))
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
                    OnUsageDeviceRenamedAsync);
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

        // Do not rewrite names while the person is typing one.
        if (!canMutate)
        {
            return;
        }

        foreach (var pair in usageRowIndex)
        {
            settings.Devices.TryGetValue(pair.Key, out var saved);
            deviceIndex.TryGetValue(pair.Key, out var liveDevice);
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
            today += progress.Today;
            week += progress.Week;
            month += progress.Month;
        }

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

        await settingsStore.SaveAsync(settings);
        settingsDirty = false;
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
            .InvokeAsync(() => PersistLearnedIdentityAsync(eventArgs))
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
                lastKnownIp);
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
                    identity.Preferences.DownloadKiloBytesPerSecond,
                    identity.Preferences.UploadKiloBytesPerSecond)
                .ForForwardingMode();
            await engine.ApplyRuleAsync(identity.MacKey, rule);
            UpdateKnownDeviceHints();
            await settingsStore.SaveAsync(settings);
            settingsDirty = false;
            DetailStatusText.Text = identity.PreviousMacKey is null
                ? $"Remembered {eventArgs.HostName}."
                : $"Recognized {eventArgs.HostName} after its private MAC changed.";
        }
        catch (Exception exception) when (
            exception is IOException or InvalidOperationException)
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
        if (closeAfterStop || !engine.IsRunning)
        {
            return;
        }

        eventArgs.Cancel = true;
        IsEnabled = false;
        try
        {
            await StopEngineAsync();
            await engine.DisposeAsync();
        }
        finally
        {
            closeAfterStop = true;
            Close();
        }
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
        Close();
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
