using System.Net;
using System.Net.NetworkInformation;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Shell;
using Lantern.App;
using Lantern.App.ViewModels;
using Lantern.Core.Devices;
using Lantern.Core.Settings;
using Xunit;

namespace Lantern.App.Tests;

public sealed class DeviceViewModelTests
{
    [Fact]
    public void ApplicationIcon_ContainsWindowsIconFramesForSmallAndLargeSizes()
    {
        var iconPath = Path.Combine(
            GetProjectRoot(),
            "src",
            "Lantern.App",
            "Assets",
            "SentryLAN.ico");

        Assert.True(File.Exists(iconPath), $"Missing application icon: {iconPath}");
        var bytes = File.ReadAllBytes(iconPath);
        Assert.True(bytes.Length > 6);
        Assert.Equal(new byte[] { 0, 0, 1, 0 }, bytes[..4]);
        Assert.Equal(3, BitConverter.ToUInt16(bytes, 4));
    }

    [Fact]
    public void MainWindow_LoadsBrandingChartAndUsableLimitEditors()
    {
        Exception? failure = null;
        var thread = new Thread(
            () =>
            {
                try
                {
                    var app = System.Windows.Application.Current as App ?? new App();
                    if (app.Resources.Count == 0)
                    {
                        app.InitializeComponent();
                    }

                    SolidColorBrush Brush(string key) =>
                        Assert.IsType<SolidColorBrush>(app.Resources[key]);
                    var background = Brush("WindowBackground").Color;
                    var primaryText = Brush("PrimaryText").Color;
                    var secondaryText = Brush("SecondaryText").Color;
                    var accent = Brush("Accent").Color;
                    var download = Brush("DownloadAccent").Color;
                    var upload = Brush("UploadAccent").Color;
                    var success = Brush("Success").Color;

                    Assert.True(
                        background.B > background.G && background.G > background.R,
                        "The main canvas should use layered midnight-blue neutrals.");
                    Assert.True(
                        accent.G > accent.R && accent.B > accent.R,
                        "The brand accent should be cyan rather than crimson.");
                    Assert.True(RelativeLuminance(accent) < 0.55);
                    Assert.True(ContrastRatio(primaryText, background) >= 7);
                    Assert.True(ContrastRatio(secondaryText, background) >= 4.5);
                    Assert.Equal(accent, download);
                    Assert.True(upload.B > upload.R && upload.B > upload.G);
                    Assert.True(success.G > success.R && success.G > success.B);

                    var scrollBarStyle = Assert.IsType<Style>(app.Resources[typeof(ScrollBar)]);
                    Assert.Contains(
                        scrollBarStyle.Setters,
                        setter => setter is Setter { Property: var property } &&
                                  property == Control.TemplateProperty);

                    var window = new MainWindow();
                    Assert.Equal(WindowStyle.None, window.WindowStyle);
                    Assert.Equal(ResizeMode.CanResize, window.ResizeMode);
                    var windowChrome = Assert.IsType<WindowChrome>(
                        WindowChrome.GetWindowChrome(window));
                    Assert.True(windowChrome.CaptionHeight >= 38);
                    Assert.True(windowChrome.ResizeBorderThickness.Left >= 6);
                    foreach (var name in new[]
                    {
                        "CustomTitleBar",
                        "MinimizeWindowButton",
                        "MaximizeWindowButton",
                        "CloseWindowButton",
                        "Sidebar",
                        "SidebarVersionText",
                        "BrandLogo",
                        "OverviewNavButton",
                        "ActivityNavButton",
                        "DomainRulesNavButton",
                        "AdapterStrip",
                        "MetricsPanel",
                        "ConnectedDevicesMetric",
                        "DownloadMetric",
                        "UploadMetric",
                        "ActiveRulesMetric",
                        "ActivitySection",
                        "WebsiteActivitySection",
                        "WebsiteActivityDeviceList",
                        "ClearActivityButton",
                        "DomainRulesSection",
                        "DomainPresetDeviceSelector",
                        "DomainPresetSelector",
                        "ApplyDomainPresetButton",
                        "DomainRuleDeviceSelector",
                        "DomainRuleInput",
                        "AddDomainRuleButton",
                        "DomainPresetRulesList",
                        "DomainRulesList",
                        "DomainRulesEmptyState",
                        "TrackAllDeviceUsageCheckBox",
                        "UsageTodayTotalLabel",
                        "ChartDeviceSummaryText",
                        "DeviceSection",
                        "DeviceSearchBox",
                        "DeviceFilterSelector",
                        "DeviceSortSelector",
                    })
                    {
                        Assert.NotNull(window.FindName(name));
                    }

                    var sidebarVersion = Assert.IsType<TextBlock>(
                        window.FindName("SidebarVersionText"));
                    Assert.Equal("v0.4.4", sidebarVersion.Text);
                    var wholeNetworkTracking = Assert.IsType<CheckBox>(
                        window.FindName("TrackAllDeviceUsageCheckBox"));
                    Assert.False(wholeNetworkTracking.IsChecked);

                    var minimizeButton = Assert.IsType<Button>(
                        window.FindName("MinimizeWindowButton"));
                    minimizeButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Assert.Equal(WindowState.Minimized, window.WindowState);
                    window.WindowState = WindowState.Normal;

                    var maximizeButton = Assert.IsType<Button>(
                        window.FindName("MaximizeWindowButton"));
                    maximizeButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Assert.Equal(WindowState.Maximized, window.WindowState);
                    maximizeButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Assert.Equal(WindowState.Normal, window.WindowState);

                    var closeButton = Assert.IsType<Button>(window.FindName("CloseWindowButton"));
                    closeButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Assert.Equal(WindowState.Minimized, window.WindowState);
                    Assert.False(window.ShowInTaskbar);
                    window.ShowInTaskbar = true;
                    window.WindowState = WindowState.Normal;

                    Assert.Null(window.FindName("AdapterNavButton"));

                    var adapterStrip = Assert.IsType<Border>(window.FindName("AdapterStrip"));
                    var activitySection = Assert.IsType<Border>(
                        window.FindName("ActivitySection"));
                    Assert.Equal(
                        activitySection.Margin.Left,
                        adapterStrip.Margin.Left);

                    var adapterSelector = Assert.IsType<ComboBox>(
                        window.FindName("AdapterSelector"));
                    adapterSelector.ApplyTemplate();
                    var dropDownToggle = Assert.IsType<ToggleButton>(
                        adapterSelector.Template.FindName("DropDownToggle", adapterSelector));
                    dropDownToggle.ApplyTemplate();
                    var comboBorder = Assert.IsType<Border>(
                        dropDownToggle.Template.FindName("ComboBorder", dropDownToggle));
                    Assert.True(
                        comboBorder.Padding.Left >= 10,
                        "The selected adapter text needs a visible inset from its input border. " +
                        $"Selector={adapterSelector.Padding.Left}, " +
                        $"Toggle={dropDownToggle.Padding.Left}, " +
                        $"Border={comboBorder.Padding.Left}.");

                    var localIpBlock = Assert.IsType<StackPanel>(
                        window.FindName("LocalIpBlock"));
                    Assert.True(
                        localIpBlock.Margin.Left >= 16,
                        "The Local IP block needs a visible inset from its column edge.");

                    var websiteDeviceList = Assert.IsType<ItemsControl>(
                        window.FindName("WebsiteActivityDeviceList"));
                    var activityItem = Assert.IsType<Border>(
                        websiteDeviceList.ItemTemplate.LoadContent());
                    var deviceExpander = Assert.IsType<Expander>(activityItem.Child);
                    var expandedBinding = Assert.IsType<Binding>(
                        BindingOperations.GetBinding(
                            deviceExpander,
                            Expander.IsExpandedProperty));
                    Assert.Equal("IsExpanded", expandedBinding.Path.Path);
                    Assert.Equal(BindingMode.TwoWay, expandedBinding.Mode);

                    var overviewSection = Assert.IsType<Grid>(window.FindName("OverviewSection"));
                    var websiteSection = Assert.IsType<Border>(
                        window.FindName("WebsiteActivitySection"));
                    var domainRulesSection = Assert.IsType<Border>(
                        window.FindName("DomainRulesSection"));
                    var deviceSection = Assert.IsType<Border>(
                        window.FindName("DeviceSection"));
                    Assert.Equal(Visibility.Visible, overviewSection.Visibility);
                    Assert.Equal(Visibility.Collapsed, websiteSection.Visibility);
                    Assert.Equal(Visibility.Collapsed, domainRulesSection.Visibility);
                    Assert.Equal(Visibility.Visible, deviceSection.Visibility);

                    var activityNav = Assert.IsType<Button>(window.FindName("ActivityNavButton"));
                    activityNav.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Assert.Equal(Visibility.Collapsed, overviewSection.Visibility);
                    Assert.Equal(Visibility.Visible, websiteSection.Visibility);
                    Assert.Equal(Visibility.Collapsed, deviceSection.Visibility);

                    var overviewNav = Assert.IsType<Button>(window.FindName("OverviewNavButton"));
                    overviewNav.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Assert.Equal(Visibility.Visible, overviewSection.Visibility);
                    Assert.Equal(Visibility.Collapsed, websiteSection.Visibility);
                    Assert.Equal(Visibility.Visible, deviceSection.Visibility);
                    Assert.Null(window.FindName("DeviceControlNavButton"));

                    var domainRulesNav = Assert.IsType<Button>(
                        window.FindName("DomainRulesNavButton"));
                    domainRulesNav.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Assert.Equal(Visibility.Collapsed, overviewSection.Visibility);
                    Assert.Equal(Visibility.Collapsed, websiteSection.Visibility);
                    Assert.Equal(Visibility.Visible, domainRulesSection.Visibility);
                    Assert.Equal(Visibility.Collapsed, deviceSection.Visibility);

                    var presetSelector = Assert.IsType<ComboBox>(
                        window.FindName("DomainPresetSelector"));
                    var presetNames = presetSelector.Items.Cast<object>()
                        .Select(item =>
                            item.GetType().GetProperty("Name")?.GetValue(item) as string ??
                            string.Empty)
                        .ToArray();
                    Assert.Equal(
                        ["YouTube", "Instagram", "Facebook", "Snapchat", "Discord", "Messenger"],
                        presetNames);

                    var brandLogo = Assert.IsType<Lantern.App.Controls.SentryLanLogo>(
                        window.FindName("BrandLogo"));
                    Assert.Equal(
                        "SentryLAN Control network security logo",
                        System.Windows.Automation.AutomationProperties.GetName(brandLogo));
                    Assert.True(brandLogo.Width >= 48, "The new emblem must remain readable at sidebar size.");
                    Assert.IsType<System.Windows.Shapes.Path>(brandLogo.FindName("SentryShield"));
                    Assert.IsType<System.Windows.Shapes.Path>(brandLogo.FindName("WifiSignal"));
                    Assert.IsType<System.Windows.Shapes.Ellipse>(brandLogo.FindName("NetworkHub"));
                    Assert.IsType<System.Windows.Shapes.Ellipse>(brandLogo.FindName("NetworkNodeLeft"));
                    Assert.IsType<System.Windows.Shapes.Ellipse>(brandLogo.FindName("NetworkNodeRight"));

                    var chart = Assert.IsType<Lantern.App.Controls.LiveTrafficChart>(
                        window.FindName("TrafficChart"));
                    Assert.Equal(TimeSpan.FromMinutes(10), chart.VisibleDuration);
                    Assert.Equal(138, chart.Height);
                    Assert.True(
                        chart.ClipToBounds,
                        "The traffic chart must clip strokes and markers inside its own drawing surface.");
                    var deviceGrid = Assert.IsType<DataGrid>(window.FindName("DeviceGrid"));
                    Assert.Equal(62, deviceGrid.RowHeight);
                    Assert.Equal(252, deviceGrid.Height);
                    Assert.Equal(ScrollBarVisibility.Auto, ScrollViewer.GetVerticalScrollBarVisibility(deviceGrid));
                    Assert.Equal(
                        ScrollBarVisibility.Auto,
                        ScrollViewer.GetHorizontalScrollBarVisibility(deviceGrid));
                    var deviceColumn = Assert.IsType<DataGridTemplateColumn>(deviceGrid.Columns[0]);
                    var deviceIdentity = Assert.IsType<Grid>(deviceColumn.CellTemplate!.LoadContent());
                    Assert.Equal(new GridLength(36), deviceIdentity.ColumnDefinitions[0].Width);
                    var deviceIconBorder = Assert.IsType<Border>(deviceIdentity.Children[0]);
                    var deviceIcon = Assert.IsType<System.Windows.Shapes.Path>(deviceIconBorder.Child);
                    var deviceIconBinding = Assert.IsType<Binding>(
                        BindingOperations.GetBinding(
                            deviceIcon,
                            System.Windows.Shapes.Path.DataProperty));
                    Assert.Equal("DeviceIconGeometry", deviceIconBinding.Path.Path);
                    var deviceNameEditor = Assert.IsType<TextBox>(
                        deviceIdentity.FindName("DeviceNameEditor"));
                    Assert.Equal(18, deviceNameEditor.Height);
                    Assert.Equal(18, deviceNameEditor.MinHeight);
                    Assert.Equal(new Thickness(0), deviceNameEditor.Margin);
                    Assert.Equal(new Thickness(0), deviceNameEditor.Padding);
                    var deviceMetadata = Assert.IsType<StackPanel>(
                        deviceIdentity.FindName("DeviceMetadata"));
                    Assert.Equal(new Thickness(0), deviceMetadata.Margin);
                    var deviceType = Assert.IsType<TextBlock>(
                        deviceIdentity.FindName("DeviceTypeText"));
                    var deviceTypeBinding = Assert.IsType<Binding>(
                        BindingOperations.GetBinding(deviceType, TextBlock.TextProperty));
                    Assert.Equal("DeviceTypeLabel", deviceTypeBinding.Path.Path);
                    var macAddress = Assert.IsType<TextBlock>(
                        deviceIdentity.FindName("DeviceMacAddress"));
                    Assert.Equal(9, macAddress.FontSize);
                    var todayColumn = Assert.IsType<DataGridTextColumn>(
                        Assert.Single(deviceGrid.Columns, candidate => Equals(candidate.Header, "TODAY")));
                    Assert.Equal("TodayUsageText", Assert.IsType<Binding>(todayColumn.Binding).Path.Path);
                    var xaml = File.ReadAllText(Path.Combine(
                        GetProjectRoot(),
                        "src",
                        "Lantern.App",
                        "MainWindow.xaml"));
                    Assert.DoesNotContain("Text=\"LOCAL PROCESSING\"", xaml, StringComparison.Ordinal);
                    Assert.DoesNotContain("Text=\"1 sec live\"", xaml, StringComparison.Ordinal);
                    Assert.DoesNotContain("1 second samples", xaml, StringComparison.Ordinal);
                    Assert.Contains("ItemsSource=\"{Binding DomainPresetRules}\"", xaml, StringComparison.Ordinal);
                    Assert.Contains("Text=\"CONNECTED DEVICES\"", xaml, StringComparison.Ordinal);
                    Assert.Contains("Text=\"Devices &amp; speed limits\"", xaml, StringComparison.Ordinal);
                    Assert.DoesNotContain("DeviceControlNavButton", xaml, StringComparison.Ordinal);
                    Assert.Contains("ScrollViewer.HorizontalScrollBarVisibility=\"Auto\"", xaml, StringComparison.Ordinal);
                    Assert.Contains("Text=\"{Binding PresetName}\"", xaml, StringComparison.Ordinal);
                    Assert.Contains("ItemsSource=\"{Binding Domains}\"", xaml, StringComparison.Ordinal);
                    Assert.Contains("IsExpanded=\"{Binding IsExpanded, Mode=TwoWay}\"", xaml, StringComparison.Ordinal);
                    chart.Measure(new System.Windows.Size(800, 138));
                    chart.Arrange(new System.Windows.Rect(0, 0, 800, 138));
                    var emptyChartBitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(
                        800,
                        138,
                        96,
                        96,
                        System.Windows.Media.PixelFormats.Pbgra32);
                    emptyChartBitmap.Render(chart);
                    var stepperStyle = Assert.IsType<Style>(
                        window.FindResource("LimitStepButtonStyle"));
                    var arrowForeground = Assert.IsType<SolidColorBrush>(
                        Assert.Single(
                            stepperStyle.Setters.OfType<Setter>(),
                            setter => setter.Property == Control.ForegroundProperty).Value);
                    var arrowBackground = Assert.IsType<SolidColorBrush>(
                        Assert.Single(
                            stepperStyle.Setters.OfType<Setter>(),
                            setter => setter.Property == Control.BackgroundProperty).Value);
                    Assert.True(
                        ContrastRatio(arrowForeground.Color, arrowBackground.Color) >= 7,
                        "The embedded increase/decrease arrows must remain high-contrast on their button fill.");

                    var grid = deviceGrid;
                    foreach (var header in new[] { "DOWNLOAD LIMIT", "UPLOAD LIMIT" })
                    {
                        var column = Assert.IsType<DataGridTemplateColumn>(
                            Assert.Single(grid.Columns, candidate => Equals(candidate.Header, header)));
                        var templateRoot = Assert.IsAssignableFrom<System.Windows.FrameworkElement>(
                            column.CellTemplate!.LoadContent());
                        var editor = Assert.IsType<TextBox>(templateRoot.FindName("LimitEditor"));
                        var binding = Assert.IsType<Binding>(
                            BindingOperations.GetBinding(editor, TextBox.TextProperty));

                        var expectedPath = header == "DOWNLOAD LIMIT"
                            ? "DownloadLimitDisplayValue"
                            : "UploadLimitDisplayValue";
                        Assert.Equal(expectedPath, binding.Path.Path);
                        Assert.Equal(
                            UpdateSourceTrigger.PropertyChanged,
                            binding.UpdateSourceTrigger);
                        Assert.Equal(350, binding.Delay);
                        var unit = Assert.IsType<TextBlock>(templateRoot.FindName("LimitUnitText"));
                        var unitBinding = Assert.IsType<Binding>(
                            BindingOperations.GetBinding(unit, TextBlock.TextProperty));
                        Assert.Equal(
                            header == "DOWNLOAD LIMIT" ? "DownloadLimitUnit" : "UploadLimitUnit",
                            unitBinding.Path.Path);
                        var increase = Assert.IsType<System.Windows.Controls.Primitives.RepeatButton>(
                            templateRoot.FindName("LimitStepUpButton"));
                        var decrease = Assert.IsType<System.Windows.Controls.Primitives.RepeatButton>(
                            templateRoot.FindName("LimitStepDownButton"));
                        Assert.Equal("M1,5 L5,1 L9,5", increase.Content);
                        Assert.Equal("M1,1 L5,5 L9,1", decrease.Content);
                        Assert.Equal(450, increase.Delay);
                        Assert.Equal(90, increase.Interval);
                        var stepperSurface = Assert.IsType<Border>(
                            templateRoot.FindName("LimitStepperSurface"));
                        Assert.Equal(30, stepperSurface.Width);
                        Assert.True(column.MinWidth >= 190);
                    }

                    var usageCards = Assert.IsType<ItemsControl>(window.FindName("UsageCards"));
                    var usageTemplate = Assert.IsType<DataTemplate>(usageCards.ItemTemplate);
                    var usageTemplateRoot = Assert.IsAssignableFrom<FrameworkElement>(
                        usageTemplate.LoadContent());
                    var quotaPeriods = Assert.IsType<ItemsControl>(
                        usageTemplateRoot.FindName("QuotaPeriodsList"));
                    var quotaPeriodTemplate = Assert.IsType<DataTemplate>(quotaPeriods.ItemTemplate);
                    var quotaPeriodTemplateRoot = Assert.IsAssignableFrom<FrameworkElement>(
                        quotaPeriodTemplate.LoadContent());
                    Assert.IsType<TextBox>(quotaPeriodTemplateRoot.FindName("QuotaGbEditor"));
                    var quotaUp = Assert.IsType<RepeatButton>(
                        quotaPeriodTemplateRoot.FindName("QuotaStepUpButton"));
                    var quotaDown = Assert.IsType<RepeatButton>(
                        quotaPeriodTemplateRoot.FindName("QuotaStepDownButton"));
                    Assert.Equal("Up", quotaUp.Tag);
                    Assert.Equal("Down", quotaDown.Tag);
                    Assert.Equal(450, quotaUp.Delay);
                    Assert.Equal(90, quotaUp.Interval);
                    Assert.NotNull(quotaPeriodTemplateRoot.FindName("QuotaStepperSurface"));

                    var now = DateTimeOffset.Parse("2026-08-01T12:00:00Z");
                    DeviceViewModel CreateDevice(
                        string mac,
                        string ip,
                        string name,
                        double download,
                        bool isGateway)
                    {
                        var snapshot = new DeviceSnapshot(
                            PhysicalAddress.Parse(mac),
                            IPAddress.Parse(ip),
                            name,
                            now,
                            now,
                            download,
                            0);
                        var device = new DeviceViewModel(_ => Task.CompletedTask);
                        device.Initialize(
                            snapshot,
                            null,
                            isGateway,
                            isGateway ? "Gateway — protected" : "Online");
                        return device;
                    }

                    var phoneB = CreateDevice(
                        "0E4F69CCE4F0",
                        "192.168.31.213",
                        "Phone B",
                        10,
                        false);
                    var gateway = CreateDevice(
                        "64644A380A15",
                        "192.168.31.1",
                        "Gateway",
                        10_000,
                        true);
                    var phoneA = CreateDevice(
                        "D2574CDCA5B2",
                        "192.168.31.225",
                        "Phone A",
                        1_000,
                        false);
                    window.Devices.Add(phoneB);
                    window.Devices.Add(gateway);
                    window.Devices.Add(phoneA);

                    var deviceView = CollectionViewSource.GetDefaultView(window.Devices);
                    deviceView.Refresh();
                    Assert.Equal(
                        new[] { "Phone A", "Phone B", "Gateway" },
                        deviceView.Cast<DeviceViewModel>().Select(device => device.DisplayName));

                    phoneB.Update(
                        new DeviceSnapshot(
                            PhysicalAddress.Parse("0E4F69CCE4F0"),
                            IPAddress.Parse("192.168.31.213"),
                            "Phone B",
                            now,
                            now,
                            50_000,
                            0),
                        null);
                    deviceView.Refresh();
                    Assert.Equal(
                        new[] { "Phone A", "Phone B", "Gateway" },
                        deviceView.Cast<DeviceViewModel>().Select(device => device.DisplayName));

                    phoneB.SetTodayUsage(12_345);
                    Assert.Equal("12.35 KB", phoneB.TodayUsageText);
                    var detailsWindow = new DeviceDetailsWindow(phoneB);
                    Assert.Same(phoneB, detailsWindow.DataContext);
                    Assert.Equal("Phone B — SentryLAN device details", detailsWindow.Title);
                    Assert.IsType<TextBlock>(detailsWindow.FindName("IpAddressValue"));
                    Assert.IsType<TextBlock>(detailsWindow.FindName("TodayUsageValue"));
                    Assert.IsType<TextBlock>(detailsWindow.FindName("DownloadLimitValue"));
                    Assert.IsType<Button>(detailsWindow.FindName("CloseButton"));
                    detailsWindow.Close();

                    var searchBox = Assert.IsType<TextBox>(window.FindName("DeviceSearchBox"));
                    searchBox.Text = "Phone A";
                    Assert.Single(deviceView.Cast<DeviceViewModel>());
                    Assert.Equal("Phone A", deviceView.Cast<DeviceViewModel>().Single().DisplayName);
                    searchBox.Text = string.Empty;

                    var sortSelector = Assert.IsType<ComboBox>(window.FindName("DeviceSortSelector"));
                    sortSelector.SelectedIndex = 1;
                    Assert.Equal(
                        new[] { "Phone B", "Phone A", "Gateway" },
                        deviceView.Cast<DeviceViewModel>().Select(device => device.DisplayName));
                    sortSelector.SelectedIndex = 0;

                    var topStatus = Assert.IsType<TextBlock>(window.FindName("TopStatusText"));
                    var uptime = Assert.IsType<TextBlock>(window.FindName("UptimeText"));
                    topStatus.Text = "Active";
                    uptime.Text = "Active 00:36:10";
                    var refreshTimer = Assert.IsType<System.Windows.Threading.DispatcherTimer>(
                        typeof(MainWindow)
                            .GetField(
                                "refreshTimer",
                                System.Reflection.BindingFlags.Instance |
                                System.Reflection.BindingFlags.NonPublic)!
                            .GetValue(window));
                    refreshTimer.Start();
                    var applyEngineState = typeof(MainWindow).GetMethod(
                        "ApplyEngineState",
                        System.Reflection.BindingFlags.Instance |
                        System.Reflection.BindingFlags.NonPublic);
                    Assert.NotNull(applyEngineState);
                    applyEngineState.Invoke(window, [false]);

                    Assert.Equal("Idle", topStatus.Text);
                    Assert.Equal("Idle", uptime.Text);
                    Assert.False(refreshTimer.IsEnabled);
                    Assert.Equal(Visibility.Visible, Assert.IsType<Button>(window.FindName("StartButton")).Visibility);
                    Assert.Equal(Visibility.Collapsed, Assert.IsType<Button>(window.FindName("StopButton")).Visibility);

                    window.Close();
                }
                catch (Exception exception)
                {
                    failure = exception;
                }
            });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (failure is not null)
        {
            throw failure;
        }
    }

    [Fact]
    public void Initialize_RestoresBothSavedBandwidthLimits()
    {
        var now = DateTimeOffset.Parse("2026-07-31T00:00:00Z");
        var snapshot = new DeviceSnapshot(
            PhysicalAddress.Parse("E261190DBD54"),
            IPAddress.Parse("192.168.31.61"),
            "Phone",
            now,
            now,
            0,
            0);
        var preferences = new DevicePreferences
        {
            DownloadLimitEnabled = true,
            UploadLimitEnabled = true,
            DownloadKiloBytesPerSecond = 250,
            UploadKiloBytesPerSecond = 75,
        };
        var viewModel = new DeviceViewModel(_ => Task.CompletedTask);

        viewModel.Initialize(snapshot, preferences, false, "Online");

        Assert.Equal(250, viewModel.DownloadLimit);
        Assert.Equal(75, viewModel.UploadLimit);
    }

    [Fact]
    public void Update_ExposesNumericRatesForDashboardAggregation()
    {
        var now = DateTimeOffset.Parse("2026-07-31T00:00:00Z");
        var snapshot = new DeviceSnapshot(
            PhysicalAddress.Parse("0E4F69CCE4F0"),
            IPAddress.Parse("192.168.31.213"),
            "POCO-F6",
            now,
            now,
            1_250,
            375);
        var viewModel = new DeviceViewModel(_ => Task.CompletedTask);

        viewModel.Initialize(snapshot, null, false, "Online");

        Assert.Equal(1_250, viewModel.DownloadBytesPerSecond);
        Assert.Equal(375, viewModel.UploadBytesPerSecond);
    }

    [Fact]
    public void EditableName_SavesManualAliasAndOverridesAutomaticNames()
    {
        var now = DateTimeOffset.Parse("2026-07-31T00:00:00Z");
        var snapshot = new DeviceSnapshot(
            PhysicalAddress.Parse("0E4F69CCE4F0"),
            IPAddress.Parse("192.168.31.213"),
            "POCO-F6",
            now,
            now,
            0,
            0);
        var changes = 0;
        var viewModel = new DeviceViewModel(
            _ =>
            {
                changes++;
                return Task.CompletedTask;
            });
        viewModel.Initialize(snapshot, null, false, "Online");

        viewModel.EditableName = "  Omar's phone  ";
        viewModel.Update(snapshot with { HostName = "Android" }, null);

        Assert.Equal("Omar's phone", viewModel.Alias);
        Assert.Equal("Omar's phone", viewModel.DisplayName);
        Assert.Equal(1, changes);
    }

    [Fact]
    public void SpeedLimitMegabitsPerSecond_ConvertsToPersistedKilobytesAndZeroIsUnlimited()
    {
        var now = DateTimeOffset.Parse("2026-07-31T00:00:00Z");
        var snapshot = new DeviceSnapshot(
            PhysicalAddress.Parse("0E4F69CCE4F0"),
            IPAddress.Parse("192.168.31.213"),
            "POCO-F6",
            now,
            now,
            0,
            0);
        var viewModel = new DeviceViewModel(_ => Task.CompletedTask);
        viewModel.Initialize(snapshot, new DevicePreferences(), false, "Online");

        Assert.Equal(0, viewModel.DownloadLimitMegabitsPerSecond);
        Assert.Equal(0, viewModel.UploadLimitMegabitsPerSecond);
        Assert.Equal("Mbps", viewModel.DownloadLimitUnit);
        Assert.Equal("Mbps", viewModel.UploadLimitUnit);

        viewModel.DownloadLimitMegabitsPerSecond = 1.6;
        viewModel.UploadLimitMegabitsPerSecond = 0.8;

        Assert.Equal(200, viewModel.DownloadLimit);
        Assert.Equal(100, viewModel.UploadLimit);
        Assert.Equal(1.6, viewModel.DownloadLimitMegabitsPerSecond);
        Assert.Equal(0.8, viewModel.UploadLimitMegabitsPerSecond);

        viewModel.DownloadLimitMegabitsPerSecond = 0;
        viewModel.UploadLimitMegabitsPerSecond = 0;
        Assert.Equal(0, viewModel.DownloadLimit);
        Assert.Equal(0, viewModel.UploadLimit);
    }

    [Fact]
    public void Initialize_IgnoresLegacySpeedValuesWithoutExplicitEnableFlags()
    {
        var now = DateTimeOffset.Parse("2026-07-31T00:00:00Z");
        var snapshot = new DeviceSnapshot(
            PhysicalAddress.Parse("0E4F69CCE4F0"),
            IPAddress.Parse("192.168.31.213"),
            "POCO-F6",
            now,
            now,
            0,
            0);
        var preferences = new DevicePreferences
        {
            DownloadKiloBytesPerSecond = 6_000,
            UploadKiloBytesPerSecond = 3_000,
        };
        var viewModel = new DeviceViewModel(_ => Task.CompletedTask);

        viewModel.Initialize(snapshot, preferences, false, "Online");

        Assert.Equal(0, viewModel.DownloadLimit);
        Assert.Equal(0, viewModel.UploadLimit);
        Assert.False(viewModel.HasActiveRule);
    }

    [Fact]
    public void SetPresence_ShowsOfflineWithoutDiscardingTheDevice()
    {
        var now = DateTimeOffset.Parse("2026-08-01T12:00:00Z");
        var snapshot = new DeviceSnapshot(
            PhysicalAddress.Parse("0E4F69CCE4F0"),
            IPAddress.Parse("192.168.31.213"),
            "POCO-F6",
            now,
            now,
            0,
            0);
        var viewModel = new DeviceViewModel(_ => Task.CompletedTask);
        viewModel.Initialize(snapshot, null, false, "Online");

        viewModel.SetPresence(false);

        Assert.False(viewModel.IsOnline);
        Assert.Equal("Offline", viewModel.ProtectedReason);
    }

    [Fact]
    public void HasActiveRule_IsFalseForProtectedDevicesEvenWithSavedLimits()
    {
        var now = DateTimeOffset.Parse("2026-07-31T00:00:00Z");
        var snapshot = new DeviceSnapshot(
            PhysicalAddress.Parse("64644A380A15"),
            IPAddress.Parse("192.168.31.1"),
            "Gateway",
            now,
            now,
            0,
            0);
        var preferences = new DevicePreferences
        {
            DownloadLimitEnabled = true,
            DownloadKiloBytesPerSecond = 500,
        };
        var viewModel = new DeviceViewModel(_ => Task.CompletedTask);

        viewModel.Initialize(snapshot, preferences, true, "Gateway — protected");

        Assert.False(viewModel.HasActiveRule);
    }

    private static string GetProjectRoot([CallerFilePath] string sourcePath = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(sourcePath)!, "..", ".."));

    private static double ContrastRatio(
        System.Windows.Media.Color lighter,
        System.Windows.Media.Color darker)
    {
        var first = RelativeLuminance(lighter);
        var second = RelativeLuminance(darker);
        return (Math.Max(first, second) + 0.05) / (Math.Min(first, second) + 0.05);
    }

    private static double RelativeLuminance(System.Windows.Media.Color color)
    {
        static double Channel(byte value)
        {
            var normalized = value / 255D;
            return normalized <= 0.04045
                ? normalized / 12.92
                : Math.Pow((normalized + 0.055) / 1.055, 2.4);
        }

        return (0.2126 * Channel(color.R)) +
               (0.7152 * Channel(color.G)) +
               (0.0722 * Channel(color.B));
    }
}
