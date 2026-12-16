using System.IO;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using Lantern.Core.Control;
using Lantern.Core.Devices;
using Lantern.Core.Networking;
using SharpPcap;
using SharpPcap.LibPcap;

namespace Lantern.App.Services;

public sealed class PcapLanEngine : IAsyncDisposable
{
    public static TimeSpan ProbeInterval { get; } = TimeSpan.FromMilliseconds(10);

    public static TimeSpan ProbeReplyWindow { get; } = TimeSpan.FromMilliseconds(800);

    private readonly object arpSendSync = new();
    private readonly SemaphoreSlim refreshSync = new(1, 1);
    private readonly SemaphoreSlim stopSync = new(1, 1);
    private readonly TrafficPolicy policy;
    private readonly DeviceRegistry registry;
    private readonly PassiveDiscoveryProfile discoveryProfile =
        PassiveDiscoveryProfile.Default;
    private readonly ClientMappingCache clientMappings = new();
    private readonly ResolvedDeviceNameClaims resolvedNameClaims = new(Dns.GetHostName());
    private readonly ConcurrentDictionary<string, byte> resolvingNames =
        new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? engineCancellation;
    private Task? backgroundTask;
    private LibPcapLiveDevice? arpDevice;
    private LibPcapLiveDevice? forwardingDevice;
    private AdapterProfile? profile;
    private PhysicalAddress? gatewayMac;
    private FrameRouter? frameRouter;
    private TaskCompletionSource<PhysicalAddress>? gatewayResolution;
    private ConcurrentDictionary<IPAddress, PhysicalAddress>? activeProbeReplies;
    private ConcurrentDictionary<string, IPAddress>? activeKnownDeviceReplies;
    private KnownDeviceHint[] knownDeviceHints = [];
    private string[] rejectedResolvedNames = [];
    private string? backgroundFailure;
    private volatile bool controlling;
    private volatile bool restoring;
    private long forwardedPacketCount;
    private long droppedPacketCount;
    private SendQueue? forwardingSendQueue;
    private bool nativeSendQueueDisabled;
    private long forwardingQueueStartedAt;
    private readonly object forwardingQueueSync = new();
    private readonly ForwardingPacer forwardingPacer = new();
    private readonly ConcurrentDictionary<string, KeyValuePair<IPAddress, PhysicalAddress>>
        interceptedClients = new(StringComparer.OrdinalIgnoreCase);
    private readonly ForwardingSendFailureTracker forwardingSendFailures = new();
    private readonly ConcurrentDictionary<string, byte> bypassedForwardingDevices =
        new(StringComparer.OrdinalIgnoreCase);

    public PcapLanEngine(DeviceRegistry registry, TrafficPolicy policy)
    {
        this.registry = registry;
        this.policy = policy;
    }

    public bool IsRunning => arpDevice is not null || forwardingDevice is not null;

    public bool IsControlling => controlling;

    public long ForwardedPacketCount => Interlocked.Read(ref forwardedPacketCount);

    public long DroppedPacketCount => Interlocked.Read(ref droppedPacketCount);

    public string DriverName { get; private set; } = "Not started";

    public event EventHandler<string>? StatusChanged;

    public event EventHandler<PcapEngineStateChangedEventArgs>? StateChanged;

    public event EventHandler<DeviceIdentityLearnedEventArgs>? DeviceIdentityLearned;

    public event EventHandler<DeviceDomainObservedEventArgs>? DeviceDomainObserved;

    public void ReplaceKnownDeviceHints(IEnumerable<KnownDeviceHint> hints)
    {
        ArgumentNullException.ThrowIfNull(hints);
        knownDeviceHints = hints
            .Where(hint => !hint.MacAddress.Equals(PhysicalAddress.None))
            .DistinctBy(hint => TrafficPolicy.NormalizeMac(hint.MacAddress.ToString()))
            .ToArray();
    }

    public void ReplaceRejectedResolvedNames(IEnumerable<string> names)
    {
        ArgumentNullException.ThrowIfNull(names);
        rejectedResolvedNames = names.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        resolvedNameClaims.Reset(rejectedResolvedNames);
    }

    public async Task StartAsync(AdapterProfile adapter, CancellationToken cancellationToken)
    {
        if (IsRunning)
        {
            return;
        }

        await NpfDriverService.EnsureAvailableAsync(cancellationToken);
        profile = adapter;
        clientMappings.BeginAdapter(adapter.Id);
        interceptedClients.Clear();
        forwardingSendFailures.Clear();
        bypassedForwardingDevices.Clear();
        resolvedNameClaims.Reset(rejectedResolvedNames);
        resolvingNames.Clear();
        registry.BeginSession();
        registry.Observe(
            adapter.LocalAddress,
            adapter.LocalMac,
            DateTimeOffset.UtcNow,
            GetKnownHostName(adapter.LocalMac) ?? Dns.GetHostName());
        var clients = clientMappings.Mappings;
        restoring = false;
        backgroundFailure = null;
        nativeSendQueueDisabled = false;
        Interlocked.Exchange(ref forwardedPacketCount, 0);
        Interlocked.Exchange(ref droppedPacketCount, 0);
        gatewayResolution = new TaskCompletionSource<PhysicalAddress>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        var captureDevice = LibPcapLiveDeviceList.Instance
            .FirstOrDefault(candidate => candidate.MacAddress?.Equals(adapter.LocalMac) == true)
            ?? throw new InvalidOperationException(
                $"WinPcap could not match the Windows adapter “{adapter.Name}”.");

        try
        {
            arpDevice = captureDevice;
            arpDevice.OnPacketArrival += OnArpPacketArrival;
            arpDevice.Open(PcapCaptureConfiguration.CreateForArpDiscovery());
            arpDevice.Filter = "arp";
            arpDevice.StartCapture();

            forwardingDevice = new LibPcapLiveDevice(
                captureDevice.Interface ??
                throw new InvalidOperationException("The capture adapter has no interface."));
            forwardingDevice.Open(PcapCaptureConfiguration.CreateForForwarding());
            var forwardingFilter = ForwardingCaptureFilter.ForAdapter(adapter.LocalMac);
            forwardingDevice.Filter = forwardingFilter;
            DriverName = captureDevice.Description ?? captureDevice.Name;
            EngineDiagnostics.WriteMessage(
                "Forwarding configuration",
                $"Adapter: {DriverName}{Environment.NewLine}" +
                $"MAC: {adapter.LocalMac}{Environment.NewLine}" +
                $"Capture filter: {forwardingFilter}{Environment.NewLine}" +
                $"Native Npcap send queue available: {SendQueue.IsHardwareAccelerated}{Environment.NewLine}" +
                $"Send batch threshold: {ForwardingBatchPolicy.FlushAtBytes} bytes; " +
                $"maximum batch age: {ForwardingBatchPolicy.MaximumQueueAge.TotalMilliseconds:0.##} ms." + Environment.NewLine +
                "Paced traffic uses direct packet injection; native SendQueue is reserved for unpaced traffic.");
            RaiseStatus($"Resolving gateway {adapter.GatewayAddress}…");

            SendArpPacket(
                EthernetFrameCodec.BuildArpRequest(
                    adapter.LocalMac,
                    adapter.LocalAddress,
                    adapter.GatewayAddress));

            gatewayMac = await gatewayResolution.Task.WaitAsync(
                TimeSpan.FromSeconds(4),
                cancellationToken);
            registry.Observe(
                adapter.GatewayAddress,
                gatewayMac,
                DateTimeOffset.UtcNow,
                "Gateway");

            forwardingPacer.Clear();
            frameRouter = new FrameRouter(
                adapter.LocalMac,
                adapter.LocalAddress,
                gatewayMac,
                clients,
                policy,
                enforceRateLimits: false,
                recordUsageImmediately: false,
                deferQuotaEnforcement: true);

            RaiseStatus("Loading devices already observed by Windows…");
            engineCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            controlling = true;
            var forwarderStarted = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var forwardingTask = Task.Run(
                () => RunForwardingLoop(engineCancellation.Token, forwarderStarted));
            var pacingTask = Task.Run(
                () => RunPacedForwardingLoop(engineCancellation.Token));
            backgroundTask = Task.WhenAll(forwardingTask, pacingTask);
            await forwarderStarted.Task.WaitAsync(
                TimeSpan.FromSeconds(2),
                cancellationToken);

            await RefreshNeighborsAsync(engineCancellation.Token);

            PoisonClients();
            backgroundTask = Task.WhenAll(
                forwardingTask,
                pacingTask,
                RunMaintenanceAsync(engineCancellation.Token));
            const string activeMessage =
                "Live monitoring active — 0 KB/s is unlimited and remains visible.";
            RaiseStatus(activeMessage);
            RaiseStateChanged(true, activeMessage);
        }
        catch (Exception exception)
        {
            EngineDiagnostics.Write("LAN control startup failed", exception);
            var forwardingFailure = backgroundFailure;
            Interlocked.CompareExchange(
                ref backgroundFailure,
                $"Startup failed: {exception.Message}",
                null);
            await StopAsync();
            if (forwardingFailure is not null)
            {
                throw new InvalidOperationException(forwardingFailure, exception);
            }

            throw;
        }
    }

    public async Task<DiscoveryRefreshResult> RefreshNeighborsAsync(
        CancellationToken cancellationToken = default)
    {
        await refreshSync.WaitAsync(cancellationToken);
        try
        {
            return await RefreshNeighborsCoreAsync(cancellationToken);
        }
        finally
        {
            refreshSync.Release();
        }
    }

    private async Task<DiscoveryRefreshResult> RefreshNeighborsCoreAsync(
        CancellationToken cancellationToken)
    {
        foreach (var device in registry.Peek()
                     .Where(device => string.IsNullOrWhiteSpace(device.HostName)))
        {
            resolvingNames.TryRemove(device.MacAddress.ToString(), out _);
        }

        var clients = clientMappings.Mappings;
        var activeProfile = profile ??
            throw new InvalidOperationException("Select and start an adapter before refreshing.");
        var probeReplies = new ConcurrentDictionary<IPAddress, PhysicalAddress>();
        var knownReplies = new ConcurrentDictionary<string, IPAddress>(
            StringComparer.OrdinalIgnoreCase);
        activeProbeReplies = probeReplies;
        activeKnownDeviceReplies = knownReplies;
        int probesSent;
        try
        {
            probesSent = await ProbeSubnetAsync(activeProfile, cancellationToken);
        }
        finally
        {
            activeProbeReplies = null;
            activeKnownDeviceReplies = null;
        }

        foreach (var discovered in probeReplies)
        {
            registry.Observe(
                discovered.Key,
                discovered.Value,
                DateTimeOffset.UtcNow,
                GetKnownHostName(discovered.Value));
        }

        await RefreshWindowsNeighborCacheAsync(
            activeProfile,
            clients,
            cancellationToken);

        return new DiscoveryRefreshResult(
            probesSent,
            probeReplies.Count,
            clients.Count);
    }

    private async Task RefreshWindowsNeighborCacheAsync(
        AdapterProfile activeProfile,
        ConcurrentDictionary<IPAddress, PhysicalAddress> clients,
        CancellationToken cancellationToken)
    {
        var neighbors = await WindowsNeighborCache.ReadAsync(
            activeProfile,
            cancellationToken);
        var requestedRealMappings = false;
        foreach (var neighbor in neighbors)
        {
            if (neighbor.Address.Equals(activeProfile.GatewayAddress))
            {
                registry.Observe(
                    neighbor.Address,
                    neighbor.MacAddress,
                    DateTimeOffset.UtcNow,
                    "Gateway");
                continue;
            }

            if (neighbor.MacAddress.Equals(activeProfile.LocalMac))
            {
                _ = await WindowsNeighborCache.DeleteAsync(
                    activeProfile,
                    neighbor.Address,
                    cancellationToken);
                requestedRealMappings |= TrySendDiscoveryArpPacket(
                    EthernetFrameCodec.BuildArpRequest(
                        activeProfile.LocalMac,
                        activeProfile.LocalAddress,
                        neighbor.Address),
                    $"refresh mapping for {neighbor.Address}");
                continue;
            }

            var needsPoison = clientMappings.Upsert(neighbor.Address, neighbor.MacAddress);
            frameRouter?.UpdateClient(neighbor.Address, neighbor.MacAddress);
            registry.Remember(
                neighbor.Address,
                neighbor.MacAddress,
                DateTimeOffset.UtcNow,
                GetKnownHostName(neighbor.MacAddress));
            _ = ResolveNameAsync(neighbor.Address, neighbor.MacAddress);
            if (controlling && needsPoison)
            {
                PoisonClient(
                    new KeyValuePair<IPAddress, PhysicalAddress>(
                        neighbor.Address,
                        neighbor.MacAddress));
            }
        }

        if (requestedRealMappings)
        {
            await Task.Delay(250, cancellationToken);
        }
    }

    private async Task<int> ProbeSubnetAsync(
        AdapterProfile activeProfile,
        CancellationToken cancellationToken)
    {
        var probesSent = 0;
        var hints = knownDeviceHints
            .Where(hint => !hint.MacAddress.Equals(activeProfile.LocalMac))
            .ToArray();

        // Try remembered addresses first. This usually rediscovers a client in
        // milliseconds without scanning the rest of the subnet.
        foreach (var hint in hints.Where(hint => hint.LastKnownIp is not null))
        {
            if (TrySendDiscoveryArpPacket(
                    EthernetFrameCodec.BuildUnicastArpRequest(
                        activeProfile.LocalMac,
                        activeProfile.LocalAddress,
                        hint.MacAddress,
                        hint.LastKnownIp!),
                    $"probe remembered device {hint.LastKnownIp}"))
            {
                probesSent++;
            }
        }

        if (hints.Any(hint => hint.LastKnownIp is not null))
        {
            await Task.Delay(TimeSpan.FromMilliseconds(150), cancellationToken);
        }

        foreach (var address in IPv4DiscoveryRange.EnumerateHosts(
                     activeProfile.LocalAddress,
                     activeProfile.PrefixLength))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!address.Equals(activeProfile.GatewayAddress))
            {
                // Keep ordinary broadcast discovery for wired clients.
                if (TrySendDiscoveryArpPacket(
                        EthernetFrameCodec.BuildArpRequest(
                            activeProfile.LocalMac,
                            activeProfile.LocalAddress,
                            address),
                        $"broadcast discovery probe for {address}"))
                {
                    probesSent++;
                }

                // Some inexpensive access points suppress broadcast ARP from
                // Ethernet to Wi-Fi. Addressing the request directly to a
                // remembered client MAC crosses those bridges without changing
                // the router or client ARP tables.
                foreach (var hint in hints)
                {
                    var key = TrafficPolicy.NormalizeMac(hint.MacAddress.ToString());
                    if (activeKnownDeviceReplies?.ContainsKey(key) == true ||
                        Equals(hint.LastKnownIp, address))
                    {
                        continue;
                    }

                    if (TrySendDiscoveryArpPacket(
                            EthernetFrameCodec.BuildUnicastArpRequest(
                                activeProfile.LocalMac,
                                activeProfile.LocalAddress,
                                hint.MacAddress,
                                address),
                            $"unicast discovery probe for {address}"))
                    {
                        probesSent++;
                    }
                }
            }

            // Pace broadcasts so discovery remains invisible to games and calls.
            await Task.Delay(ProbeInterval, cancellationToken);
        }

        // Give replies time to reach the ARP capture callback before the snapshot.
        await Task.Delay(ProbeReplyWindow, cancellationToken);
        return probesSent;
    }

    public async Task StopAsync()
    {
        await stopSync.WaitAsync();
        try
        {
            if (!IsRunning && profile is null)
            {
                return;
            }

            restoring = true;
            forwardingPacer.Clear();
            try
            {
                await ForwardingShutdown.RunAsync(
                    () => arpDevice is null ? Task.CompletedTask : RestoreArpAsync(),
                    () =>
                    {
                        controlling = false;
                        engineCancellation?.Cancel();
                    },
                    AwaitBackgroundTaskAsync);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                RaiseStatus(
                    $"Network restoration reported an error; closing safely: {exception.Message}");
            }

            DisposeForwardingQueue();

            if (arpDevice is not null)
            {
                try
                {
                    arpDevice.StopCapture();
                }
                catch (InvalidOperationException)
                {
                }

                arpDevice.OnPacketArrival -= OnArpPacketArrival;
                arpDevice.Close();
                arpDevice = null;
            }

            if (forwardingDevice is not null)
            {
                forwardingDevice.Close();
                forwardingDevice = null;
            }

            engineCancellation?.Dispose();
            engineCancellation = null;
            backgroundTask = null;
            frameRouter = null;
            gatewayMac = null;
            profile = null;
            restoring = false;
            var failure = backgroundFailure;
            var stoppedMessage = failure is null
                ? "Stopped. Corrective ARP mappings were sent."
                : $"Stopped after an engine error: {failure}. Corrective ARP mappings were sent.";
            RaiseStatus(stoppedMessage);
            RaiseStateChanged(false, stoppedMessage, failure);
        }
        finally
        {
            stopSync.Release();
        }
    }

    public Task ApplyRuleAsync(string macAddress, TrafficRule rule)
    {
        var normalizedMac = TrafficPolicy.NormalizeMac(macAddress);
        return ApplyDevicePolicyChangeAsync(
            normalizedMac,
            () => policy.SetRule(normalizedMac, rule.Normalize()),
            clearPendingFrames: true);
    }

    public Task ApplyQuotaAsync(string macAddress, Lantern.Core.Usage.QuotaRule rule)
    {
        var normalizedMac = TrafficPolicy.NormalizeMac(macAddress);
        return ApplyDevicePolicyChangeAsync(
            normalizedMac,
            () => policy.SetQuota(normalizedMac, rule));
    }

    public Task ApplyBlockedDomainsAsync(string macAddress, IEnumerable<string> domains)
    {
        var normalizedMac = TrafficPolicy.NormalizeMac(macAddress);
        var snapshot = domains?.ToArray() ??
            throw new ArgumentNullException(nameof(domains));
        return ApplyDevicePolicyChangeAsync(
            normalizedMac,
            () => policy.SetBlockedDomains(normalizedMac, snapshot));
    }

    public async Task SetTrackAllDeviceUsageAsync(bool enabled)
    {
        // Include the current neighbor cache and every peer still tracked
        // for ARP recovery, regardless of whether whole-network mode is enabled.
        var clients = GetKnownClientMappings();
        var previous = clients.ToDictionary(
            pair => pair.Key,
            pair => GetEffectiveInterceptionTargets(pair.Value.ToString()));
        var previousSetting = policy.TrackAllDeviceUsage;
        if (previousSetting == enabled)
        {
            return;
        }

        policy.TrackAllDeviceUsage = enabled;
        if (!controlling)
        {
            return;
        }

        var appliedTransitions = new List<(
            KeyValuePair<IPAddress, PhysicalAddress> Client,
            InterceptionTargets Previous,
            InterceptionTargets Current)>();
        try
        {
            foreach (var client in clients)
            {
                var oldTargets = previous[client.Key];
                var newTargets = GetEffectiveInterceptionTargets(client.Value.ToString());
                if (oldTargets == newTargets)
                {
                    continue;
                }

                await ApplyInterceptionTransitionAsync(
                    client,
                    InterceptionTransition.Between(oldTargets, newTargets));
                appliedTransitions.Add((client, oldTargets, newTargets));
            }
        }
        catch (Exception failure)
        {
            policy.TrackAllDeviceUsage = previousSetting;
            foreach (var applied in appliedTransitions.AsEnumerable().Reverse())
            {
                try
                {
                    await ApplyInterceptionTransitionAsync(
                        applied.Client,
                        InterceptionTransition.Between(applied.Current, applied.Previous));
                }
                catch (Exception exception)
                {
                    EngineDiagnostics.Write(
                        "Could not roll back a whole-network interception transition",
                        exception);
                }
            }

            EngineDiagnostics.Write(
                "Whole-network monitoring transition failed; previous mode was restored where possible",
                failure);
            RaiseStatus(
                $"Could not change whole-network monitoring mode: {failure.Message}. " +
                "The previous mode remains selected; the LAN control session is still running.");
            throw new InvalidOperationException(
                "Could not safely apply the requested whole-network monitoring mode.",
                failure);
        }
    }

    private KeyValuePair<IPAddress, PhysicalAddress>[] GetKnownClientMappings() =>
        clientMappings.Mappings
            .Concat(interceptedClients.Values)
            .DistinctBy(pair => pair.Key)
            .ToArray();

    private async Task ApplyDevicePolicyChangeAsync(
        string normalizedMac,
        Action applyChange,
        bool clearPendingFrames = false)
    {
        ArgumentNullException.ThrowIfNull(applyChange);
        var clients = GetKnownClientMappings()
            .Where(pair => string.Equals(
                TrafficPolicy.NormalizeMac(pair.Value.ToString()),
                normalizedMac,
                StringComparison.OrdinalIgnoreCase))
            .ToArray();
        var previousTargets = GetEffectiveInterceptionTargets(normalizedMac);
        applyChange();
        if (clearPendingFrames)
        {
            // Pending packets were scheduled with the previous cap. Drop only
            // this device's stale queue so the new rule takes effect immediately.
            forwardingPacer.ClearDevice(normalizedMac);
        }

        var currentTargets = GetEffectiveInterceptionTargets(normalizedMac);
        if (!controlling || previousTargets == currentTargets)
        {
            return;
        }

        try
        {
            foreach (var client in clients)
            {
                await ApplyInterceptionTransitionAsync(
                    client,
                    InterceptionTransition.Between(previousTargets, currentTargets));
            }
        }
        catch (Exception exception)
        {
            // A single client's ARP transition must not tear down forwarding for
            // every other managed device. Keep its recovery record for StopAsync.
            EngineDiagnostics.Write(
                "Device policy interception transition failed; keeping the control session alive",
                new InvalidOperationException(
                    $"Device {normalizedMac}; previous targets {previousTargets}; " +
                    $"requested targets {currentTargets}.",
                    exception));
            RaiseStatus(
                $"Could not safely update interception for device {normalizedMac}: " +
                $"{exception.Message}. Other devices remain under control; this device stays in the recovery ledger.");
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        GC.SuppressFinalize(this);
    }

    private void OnArpPacketArrival(object sender, PacketCapture capture)
    {
        if (capture.Data is { Length: >= 42 } arpData && EthernetFrameCodec.TryParseArp(arpData, out var arp))
        {
            ObserveArp(arp);
        }
    }

    private void RunForwardingLoop(
        CancellationToken cancellationToken,
        TaskCompletionSource forwarderStarted)
    {
        try
        {
            var activeDevice = forwardingDevice ??
                throw new InvalidOperationException("The forwarding adapter is not open.");
            var startupReported = false;
            var consecutiveInvalidReads = 0;
            while (!cancellationToken.IsCancellationRequested)
            {
                GetPacketStatus status;
                PacketCapture capture;
                try
                {
                    status = activeDevice.GetNextPacket(out capture);
                    consecutiveInvalidReads = 0;
                }
                catch (NullReferenceException exception) when (!cancellationToken.IsCancellationRequested)
                {
                    consecutiveInvalidReads++;
                    Interlocked.Increment(ref droppedPacketCount);
                    EngineDiagnostics.Write(
                        "Npcap GetNextPacket returned invalid native packet metadata",
                        exception);

                    if (consecutiveInvalidReads >= 3)
                    {
                        throw new InvalidOperationException(
                            "Npcap returned invalid packet metadata three times in a row. " +
                            "LAN control is stopping to restore normal network traffic.",
                            exception);
                    }

                    Thread.Yield();
                    continue;
                }

                if (!startupReported)
                {
                    ForwarderStartupPolicy.ObserveFirstRead(
                        forwarderStarted,
                        status,
                        activeDevice.LastError);
                    startupReported = true;
                }

                if (status == GetPacketStatus.ReadTimeout)
                {
                    FlushForwardingQueueIfDue();
                    continue;
                }

                if (status == GetPacketStatus.Error)
                {
                    throw new InvalidOperationException(
                        $"Packet forwarding stopped: {activeDevice.LastError}");
                }

                if (status != GetPacketStatus.PacketRead)
                {
                    continue;
                }

                // Npcap can report a PacketRead status without a usable payload
                // on some wireless-driver edge cases. Ignore that single record
                // instead of terminating the entire control session.
                ReadOnlySpan<byte> frameData;
                try
                {
                    frameData = capture.Data;
                }
                catch (NullReferenceException exception)
                {
                    consecutiveInvalidReads++;
                    Interlocked.Increment(ref droppedPacketCount);
                    EngineDiagnostics.Write("Npcap could not expose the captured frame buffer", exception);
                    if (consecutiveInvalidReads >= 3)
                    {
                        throw new InvalidOperationException(
                            "Npcap returned invalid capture buffers three times in a row. " +
                            "LAN control is stopping to restore normal network traffic.",
                            exception);
                    }

                    continue;
                }

                if (frameData.Length < 14)
                {
                    Interlocked.Increment(ref droppedPacketCount);
                    EngineDiagnostics.Write(
                        "Npcap returned an empty or truncated frame",
                        new InvalidDataException($"PacketRead returned {frameData.Length} bytes."));
                    continue;
                }

                ProcessForwardingFrame(frameData);
                FlushForwardingQueueIfDue();
            }
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            EngineDiagnostics.Write("Forwarding capture loop failed", exception);
            forwarderStarted.TrySetException(exception);
            HandleBackgroundFailure("Forwarding failed", exception);
        }
    }

    private void ProcessForwardingFrame(ReadOnlySpan<byte> bytes)
    {
        if (!controlling || restoring || frameRouter is null)
        {
            return;
        }

        ObserveControllerTraffic(bytes);
        ObserveMdnsDeviceName(bytes);

        if (DhcpHostNameParser.TryParse(bytes, out var dhcpHost))
        {
            registry.SetHostName(dhcpHost.MacAddress, dhcpHost.HostName);
            PublishDeviceIdentityLearned(new DeviceIdentityLearnedEventArgs(
                dhcpHost.MacAddress,
                dhcpHost.HostName));
        }

        var result = frameRouter.Route(bytes);
        if (result.Direction == TrafficDirection.Upload &&
            result.ClientMac is not null &&
            result.Observation is { } observation)
        {
            PublishDeviceDomainObserved(new DeviceDomainObservedEventArgs(
                result.ClientMac,
                observation,
                DateTimeOffset.UtcNow,
                result.BlockedByDomain));
        }

        if (result.Action == FrameAction.Forward &&
            result.Frame is not null &&
            result.ClientMac is not null &&
            result.Direction is { } direction)
        {
            var deviceKey = TrafficPolicy.NormalizeMac(result.ClientMac.ToString());
            var quota = policy.GetQuotaEnforcement(deviceKey);
            if (quota.State == Lantern.Core.Usage.QuotaState.Blocked)
            {
                Interlocked.Increment(ref droppedPacketCount);
                return;
            }

            var rule = policy.GetRule(deviceKey);
            var kiloBytesPerSecond = direction == TrafficDirection.Download
                ? rule.DownloadKiloBytesPerSecond
                : rule.UploadKiloBytesPerSecond;

            if (kiloBytesPerSecond > 0)
            {
                if (!forwardingPacer.TryEnqueue(
                        deviceKey,
                        direction,
                        kiloBytesPerSecond,
                        result.Frame,
                        result.MeteredByteCount,
                        result.ClientMac))
                {
                    Interlocked.Increment(ref droppedPacketCount);
                }

                return;
            }

            if (!policy.ShouldForwardUnderQuota(deviceKey, direction, result.Frame.Length))
            {
                Interlocked.Increment(ref droppedPacketCount);
                return;
            }

            if (!TrySendForwardingPacket(deviceKey, result.Frame))
            {
                return;
            }

            policy.Usage.Record(
                deviceKey,
                direction,
                Math.Max(0, result.MeteredByteCount));
            registry.RecordTraffic(
                result.ClientMac,
                direction,
                result.MeteredByteCount);
            Interlocked.Increment(ref forwardedPacketCount);
        }
        else if (result.Action == FrameAction.Drop)
        {
            Interlocked.Increment(ref droppedPacketCount);
        }
    }

    private async Task RunPacedForwardingLoop(CancellationToken cancellationToken)
    {
        try
        {
            await forwardingPacer.RunAsync(
                (clientMac, direction, bytes, meteredByteCount) =>
                {
                    if (!controlling || restoring)
                    {
                        return;
                    }

                    var deviceKey = TrafficPolicy.NormalizeMac(clientMac.ToString());
                    if (policy.GetRule(deviceKey).PauseInternet ||
                        !policy.ShouldForwardUnderQuota(deviceKey, direction, bytes.Length))
                    {
                        Interlocked.Increment(ref droppedPacketCount);
                        return;
                    }

                    if (!TrySendForwardingPacket(deviceKey, bytes, isPaced: true))
                    {
                        return;
                    }

                    policy.Usage.Record(
                        deviceKey,
                        direction,
                        Math.Max(0, meteredByteCount));
                    registry.RecordTraffic(clientMac, direction, meteredByteCount);
                    Interlocked.Increment(ref forwardedPacketCount);
                },
                () => restoring || !controlling,
                cancellationToken);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            HandleBackgroundFailure("Paced forwarding failed", exception);
        }
    }

    private void ObserveArp(ArpFrameInfo arp)
    {
        var clients = clientMappings.Mappings;
        var activeProfile = profile;
        if (activeProfile is null ||
            !arp.HasConsistentSender ||
            arp.SenderIp.Equals(IPAddress.Any) ||
            arp.SenderMac.Equals(activeProfile.LocalMac) ||
            IsZeroOrBroadcast(arp.SenderMac))
        {
            return;
        }

        if (arp.SenderIp.Equals(activeProfile.GatewayAddress))
        {
            gatewayResolution?.TrySetResult(arp.SenderMac);
            RespondToArpRequest(arp);
            return;
        }

        var needsPoison = clientMappings.Upsert(arp.SenderIp, arp.SenderMac);
        activeProbeReplies?.TryAdd(arp.SenderIp, arp.SenderMac);
        activeKnownDeviceReplies?.TryAdd(
            TrafficPolicy.NormalizeMac(arp.SenderMac.ToString()),
            arp.SenderIp);
        frameRouter?.UpdateClient(arp.SenderIp, arp.SenderMac);
        registry.Observe(
            arp.SenderIp,
            arp.SenderMac,
            DateTimeOffset.UtcNow,
            GetKnownHostName(arp.SenderMac));
        _ = ResolveNameAsync(arp.SenderIp, arp.SenderMac);
        RespondToArpRequest(arp);
        if (controlling && needsPoison)
        {
            PoisonClient(
                new KeyValuePair<IPAddress, PhysicalAddress>(
                    arp.SenderIp,
                    arp.SenderMac));
        }
    }

    private async Task ResolveNameAsync(IPAddress address, PhysicalAddress mac)
    {
        var key = mac.ToString();
        if (!resolvingNames.TryAdd(key, 0))
        {
            return;
        }

        var netBiosTask = NetBiosNameResolver.ResolveAsync(address);
        var mdnsTask = MdnsNameResolver.ResolveAsync(address, profile?.LocalAddress);
        var dnsTask = ResolveDnsNameAsync(address);
        await Task.WhenAll(netBiosTask, mdnsTask, dnsTask);
        string? duplicateDisplayName = null;
        foreach (var name in new[] { mdnsTask.Result, netBiosTask.Result, dnsTask.Result })
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            if (resolvedNameClaims.TryClaim(
                    mac,
                    name,
                    out var acceptedName,
                    out var isNewClaim))
            {
                registry.SetHostName(mac, acceptedName);
                if (isNewClaim)
                {
                    PublishDeviceIdentityLearned(new DeviceIdentityLearnedEventArgs(mac, acceptedName));
                }

                return;
            }

            // The same visible name is valid for different phones or TVs.
            // Keep it on the device row, but don't use it as a unique MAC migration key.
            duplicateDisplayName ??= name.Trim();
        }

        if (duplicateDisplayName is not null)
        {
            registry.SetHostName(mac, duplicateDisplayName);
        }
    }

    private static async Task<string?> ResolveDnsNameAsync(IPAddress address)
    {
        try
        {
            var entry = await Dns.GetHostEntryAsync(address)
                .WaitAsync(TimeSpan.FromSeconds(2));
            var name = entry.HostName.Split('.')[0].Trim();
            return name.Length == 0 || IPAddress.TryParse(name, out _) ? null : name;
        }
        catch (Exception exception) when (
            exception is System.Net.Sockets.SocketException or TimeoutException)
        {
            return null;
        }
    }

    private void ObserveControllerTraffic(ReadOnlySpan<byte> frame)
    {
        var activeProfile = profile;
        if (activeProfile is null ||
            !EthernetFrameCodec.TryParseIpv4(frame, out var ipv4))
        {
            return;
        }

        TrafficDirection? direction = null;
        if (ipv4.Source.Equals(activeProfile.LocalAddress) &&
            ipv4.SourceMac.Equals(activeProfile.LocalMac))
        {
            direction = TrafficDirection.Upload;
        }
        else if (ipv4.Destination.Equals(activeProfile.LocalAddress) &&
                 ipv4.DestinationMac.Equals(activeProfile.LocalMac))
        {
            direction = TrafficDirection.Download;
        }

        if (direction is not { } trafficDirection)
        {
            return;
        }

        // NetworkByteLength excludes Ethernet framing and includes IP/TCP/UDP headers.
        var byteCount = Math.Max(0, ipv4.NetworkByteLength);
        if (byteCount == 0)
        {
            return;
        }

        registry.RecordTraffic(activeProfile.LocalMac, trafficDirection, byteCount);
        policy.Usage.Record(
            activeProfile.LocalMac.ToString(),
            trafficDirection,
            byteCount);
    }

    private void ObserveMdnsDeviceName(ReadOnlySpan<byte> frame)
    {
        var activeProfile = profile;
        if (activeProfile is null ||
            !EthernetFrameCodec.TryParseIpv4(frame, out var ipv4) ||
            !MdnsDeviceNameParser.TryParse(frame, out var candidate) ||
            !IsInSubnet(ipv4.Source, activeProfile.LocalAddress, activeProfile.PrefixLength) ||
            ipv4.Source.Equals(activeProfile.LocalAddress) ||
            ipv4.Source.Equals(activeProfile.GatewayAddress) ||
            ipv4.SourceMac.Equals(activeProfile.LocalMac) ||
            IsZeroOrBroadcast(ipv4.SourceMac))
        {
            return;
        }

        var uniqueIdentity = resolvedNameClaims.TryClaim(
            ipv4.SourceMac,
            candidate,
            out var acceptedName,
            out var isNewClaim);
        var visibleName = uniqueIdentity ? acceptedName : candidate;

        var now = DateTimeOffset.UtcNow;
        clientMappings.Upsert(ipv4.Source, ipv4.SourceMac);
        frameRouter?.UpdateClient(ipv4.Source, ipv4.SourceMac);
        registry.Observe(ipv4.Source, ipv4.SourceMac, now, visibleName);
        if (uniqueIdentity && isNewClaim)
        {
            PublishDeviceIdentityLearned(new DeviceIdentityLearnedEventArgs(ipv4.SourceMac, acceptedName));
        }
    }

    private static bool IsInSubnet(
        IPAddress address,
        IPAddress localAddress,
        int prefixLength)
    {
        var addressBytes = address.GetAddressBytes();
        var localBytes = localAddress.GetAddressBytes();
        if (addressBytes.Length != 4 || localBytes.Length != 4)
        {
            return false;
        }

        var bits = Math.Clamp(prefixLength, 0, 32);
        var wholeBytes = bits / 8;
        var remainingBits = bits % 8;
        for (var index = 0; index < wholeBytes; index++)
        {
            if (addressBytes[index] != localBytes[index])
            {
                return false;
            }
        }

        if (remainingBits == 0)
        {
            return true;
        }

        var mask = (byte)(0xff << (8 - remainingBits));
        return (addressBytes[wholeBytes] & mask) == (localBytes[wholeBytes] & mask);
    }

    private string? GetKnownHostName(PhysicalAddress macAddress)
    {
        var key = TrafficPolicy.NormalizeMac(macAddress.ToString());
        return knownDeviceHints.FirstOrDefault(
            hint => string.Equals(
                TrafficPolicy.NormalizeMac(hint.MacAddress.ToString()),
                key,
                StringComparison.OrdinalIgnoreCase))?.HostName;
    }

    private async Task RunMaintenanceAsync(CancellationToken cancellationToken)
    {
        await Task.WhenAll(
            RunPoisonLoopAsync(cancellationToken),
            RunNeighborRefreshLoopAsync(cancellationToken));
    }

    private async Task RunPoisonLoopAsync(CancellationToken cancellationToken)
    {
        var poisonTimer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        try
        {
            while (await poisonTimer.WaitForNextTickAsync(cancellationToken))
            {
                PoisonClients();
            }
        }
        finally
        {
            poisonTimer.Dispose();
        }
    }

    private async Task RunNeighborRefreshLoopAsync(CancellationToken cancellationToken)
    {
        var refreshTimer = new PeriodicTimer(discoveryProfile.RefreshInterval);
        try
        {
            while (await refreshTimer.WaitForNextTickAsync(cancellationToken))
            {
                if (discoveryProfile.ProbeSubnetOnRefresh)
                {
                    await RefreshNeighborsAsync(cancellationToken);
                }
                else
                {
                    await RefreshCachedNeighborsAsync(cancellationToken);
                }
            }
        }
        finally
        {
            refreshTimer.Dispose();
        }
    }

    private async Task RefreshCachedNeighborsAsync(CancellationToken cancellationToken)
    {
        await refreshSync.WaitAsync(cancellationToken);
        try
        {
            var activeProfile = profile;
            if (activeProfile is null)
            {
                return;
            }

            await RefreshWindowsNeighborCacheAsync(
                activeProfile,
                clientMappings.Mappings,
                cancellationToken);
            ProbeKnownClients(activeProfile);
        }
        finally
        {
            refreshSync.Release();
        }
    }

    private void ProbeKnownClients(AdapterProfile activeProfile)
    {
        foreach (var client in clientMappings.Mappings)
        {
            _ = TrySendDiscoveryArpPacket(
                EthernetFrameCodec.BuildUnicastArpRequest(
                    activeProfile.LocalMac,
                    activeProfile.LocalAddress,
                    client.Value,
                    client.Key),
                $"refresh known client {client.Key}");
        }
    }

    private void PoisonClients()
    {
        var clients = clientMappings.Mappings;
        var activeProfile = profile;
        var activeGatewayMac = gatewayMac;
        if (!controlling || restoring || activeProfile is null || activeGatewayMac is null)
        {
            return;
        }

        foreach (var pair in clients)
        {
            PoisonClient(pair);
        }
    }

    private async Task RestoreArpAsync()
    {
        // No queued client traffic may race with the corrective ARP announcements.
        forwardingPacer.Clear();

        // Drain already-approved data frames before restoring the real ARP path.
        // If a batch send fails, still continue with corrective ARP announcements.
        try
        {
            FlushForwardingQueue();
        }
        catch (Exception exception)
        {
            RaiseStatus($"Forwarding queue could not be fully drained before restore: {exception.Message}");
        }

        var clients = interceptedClients.Values.ToArray();
        var activeProfile = profile;
        var activeGatewayMac = gatewayMac;
        if (activeProfile is null || activeGatewayMac is null || clients.Length == 0)
        {
            interceptedClients.Clear();
            return;
        }

        var pendingRestoration = new List<IPAddress>();
        foreach (var pair in clients)
        {
            var restored = false;
            for (var attempt = 0; attempt < 3 && !restored; attempt++)
            {
                try
                {
                    SendRestoreFrames(pair, activeProfile, activeGatewayMac);
                    restored = true;
                }
                catch (Exception exception)
                {
                    EngineDiagnostics.Write(
                        "Corrective ARP restoration attempt failed",
                        new InvalidOperationException(
                            $"Device IP {pair.Key}; attempt {attempt + 1}/3.",
                            exception));
                    if (attempt < 2)
                    {
                        await Task.Delay(120);
                    }
                }
            }

            if (restored)
            {
                interceptedClients.TryRemove(pair.Key.ToString(), out _);
            }
            else
            {
                pendingRestoration.Add(pair.Key);
            }
        }

        if (pendingRestoration.Count > 0)
        {
            EngineDiagnostics.WriteMessage(
                "Some corrective ARP mappings remain pending",
                $"IP addresses: {string.Join(", ", pendingRestoration)}. " +
                "Their entries remain in the recovery ledger.");
            RaiseStatus(
                $"Some devices did not accept corrective ARP frames yet: " +
                $"{string.Join(", ", pendingRestoration)}. Restart the router or wait for ARP cache expiry if connectivity remains affected.");
        }
    }

    private InterceptionTargets GetEffectiveInterceptionTargets(string macAddress)
    {
        var normalizedMac = TrafficPolicy.NormalizeMac(macAddress);
        return bypassedForwardingDevices.ContainsKey(normalizedMac)
            ? InterceptionTargets.None
            : policy.GetInterceptionTargets(normalizedMac);
    }

    private void PoisonClient(KeyValuePair<IPAddress, PhysicalAddress> client)
    {
        PoisonClient(client, GetEffectiveInterceptionTargets(client.Value.ToString()));
    }

    private void PoisonClient(
        KeyValuePair<IPAddress, PhysicalAddress> client,
        InterceptionTargets targets)
    {
        var activeProfile = profile;
        var activeGatewayMac = gatewayMac;
        var interceptionKey = client.Key.ToString();
        if (targets == InterceptionTargets.None)
        {
            // A periodic poison refresh must not forget a peer before a matching
            // corrective ARP transition has actually been sent.
            return;
        }

        if (!controlling || restoring || activeProfile is null || activeGatewayMac is null)
        {
            return;
        }

        // Record the exact peers we redirected. Stop must never send corrective
        // ARP announcements to unrelated devices that were not intercepted.
        interceptedClients[interceptionKey] = client;
        var frames = ArpInterceptionFrames.BuildPoison(
            activeProfile.LocalMac,
            activeProfile.GatewayAddress,
            activeGatewayMac,
            client.Key,
            client.Value);
        try
        {
            foreach (var frame in frames.Select(targets))
            {
                SendArpPacket(frame);
            }

            var controllerFrames = ArpInterceptionFrames.BuildControllerProtection(
                activeProfile.LocalMac,
                activeProfile.LocalAddress,
                activeGatewayMac,
                activeProfile.GatewayAddress,
                client.Value,
                client.Key);
            SendArpPacket(controllerFrames.ClientToController);
            SendArpPacket(controllerFrames.GatewayToController);
        }
        catch (Exception exception) when (
            controlling &&
            !restoring &&
            exception is not OutOfMemoryException &&
            exception is not AccessViolationException)
        {
            EngineDiagnostics.Write(
                "ARP interception send failed for one device; restoring its normal path",
                new InvalidOperationException(
                    $"Device {TrafficPolicy.NormalizeMac(client.Value.ToString())}; " +
                    $"IP {client.Key}; targets {targets}.",
                    exception));
            try
            {
                SendRestoreFrames(client, activeProfile, activeGatewayMac);
                interceptedClients.TryRemove(interceptionKey, out _);
            }
            catch (Exception restoreException)
            {
                EngineDiagnostics.Write(
                    "The device remains in the ARP recovery ledger after an interception-send failure",
                    new InvalidOperationException(
                        $"Device IP {client.Key}; ARP restoration will be retried during shutdown.",
                        restoreException));
            }

            RaiseStatus(
                $"Could not apply ARP control to device {client.Key}. Its normal path was restored where possible; other devices remain active.");
        }
    }

    private async Task ApplyInterceptionTransitionAsync(
        KeyValuePair<IPAddress, PhysicalAddress> client,
        InterceptionTransition transition)
    {
        var activeProfile = profile;
        var activeGatewayMac = gatewayMac;
        if (!controlling || restoring || activeProfile is null || activeGatewayMac is null)
        {
            return;
        }

        if (transition.Restore == InterceptionTargets.None)
        {
            PoisonClient(client);
            return;
        }

        for (var attempt = 0; attempt < 3; attempt++)
        {
            if (!controlling || restoring || arpDevice is null)
            {
                return;
            }

            SendRestoreFrames(client, activeProfile, activeGatewayMac);
            if (transition.Poison != InterceptionTargets.None)
            {
                PoisonClient(client, transition.Poison);
            }

            if (attempt < 2)
            {
                await Task.Delay(40);
            }
        }

        // Keep the peer in the restoration ledger until all corrective ARP
        // announcements have been sent successfully.
        if (transition.Poison == InterceptionTargets.None)
        {
            interceptedClients.TryRemove(client.Key.ToString(), out _);
        }
    }

    private void SendRestoreFrames(
        KeyValuePair<IPAddress, PhysicalAddress> client,
        AdapterProfile activeProfile,
        PhysicalAddress activeGatewayMac)
    {
        var restoreFrames = ArpInterceptionFrames.BuildRestore(
            activeProfile.LocalMac,
            activeProfile.GatewayAddress,
            activeGatewayMac,
            client.Key,
            client.Value);
        SendArpPacket(restoreFrames.ToClient);
        SendArpPacket(restoreFrames.ToGateway);

        // Also ask a connected client to answer the gateway itself. The direct
        // replies above cover clients that disconnected before restoration.
        var recoveryRequest = ArpInterceptionFrames.BuildRecoveryRequest(
            activeProfile.LocalMac,
            activeGatewayMac,
            activeProfile.GatewayAddress,
            client.Value,
            client.Key);
        SendArpPacket(recoveryRequest);
    }

    private void RespondToArpRequest(ArpFrameInfo request)
    {
        var clients = clientMappings.Mappings;
        var activeProfile = profile;
        var activeGatewayMac = gatewayMac;
        if (!controlling || restoring ||
            request.Operation != ArpOperation.Request ||
            activeProfile is null ||
            activeGatewayMac is null)
        {
            return;
        }

        if (request.TargetIp.Equals(activeProfile.GatewayAddress) &&
            clients.TryGetValue(request.SenderIp, out var requestingClient))
        {
            if (!GetEffectiveInterceptionTargets(requestingClient.ToString())
                    .HasFlag(InterceptionTargets.Client))
            {
                return;
            }

            var frames = ArpInterceptionFrames.BuildPoison(
                activeProfile.LocalMac,
                activeProfile.GatewayAddress,
                activeGatewayMac,
                request.SenderIp,
                requestingClient);
            try
            {
                SendArpPacket(frames.ToClient);
            }
            catch (Exception exception) when (
                exception is not OutOfMemoryException &&
                exception is not AccessViolationException)
            {
                EngineDiagnostics.Write("Could not answer one client ARP request", exception);
            }

            return;
        }

        if (request.SenderIp.Equals(activeProfile.GatewayAddress) &&
            clients.TryGetValue(request.TargetIp, out var requestedClient))
        {
            if (!GetEffectiveInterceptionTargets(requestedClient.ToString())
                    .HasFlag(InterceptionTargets.Gateway))
            {
                return;
            }

            var frames = ArpInterceptionFrames.BuildPoison(
                activeProfile.LocalMac,
                activeProfile.GatewayAddress,
                activeGatewayMac,
                request.TargetIp,
                requestedClient);
            try
            {
                SendArpPacket(frames.ToGateway);
            }
            catch (Exception exception) when (
                exception is not OutOfMemoryException &&
                exception is not AccessViolationException)
            {
                EngineDiagnostics.Write("Could not answer one gateway ARP request", exception);
            }
        }
    }

    private bool TrySendDiscoveryArpPacket(byte[] bytes, string purpose)
    {
        try
        {
            SendArpPacket(bytes);
            return true;
        }
        catch (Exception exception) when (
            exception is not OutOfMemoryException &&
            exception is not AccessViolationException)
        {
            EngineDiagnostics.Write(
                "A non-critical ARP discovery send failed; continuing device discovery",
                new InvalidOperationException(purpose, exception));
            return false;
        }
    }

    private void SendArpPacket(byte[] bytes)
    {
        var activeDevice = arpDevice ??
            throw new InvalidOperationException("The ARP capture adapter is not open.");
        lock (arpSendSync)
        {
            activeDevice.SendPacket(bytes);
        }
    }

    private bool TrySendForwardingPacket(
        string deviceMac,
        byte[] bytes,
        bool isPaced = false)
    {
        var normalizedMac = TrafficPolicy.NormalizeMac(deviceMac);
        if (restoring || !controlling || bypassedForwardingDevices.ContainsKey(normalizedMac))
        {
            return false;
        }

        try
        {
            SendForwardingPacket(bytes, isPaced);
            forwardingSendFailures.RecordSuccess(normalizedMac);
            return true;
        }
        catch (Exception exception) when (
            controlling &&
            !restoring &&
            exception is not OutOfMemoryException &&
            exception is not AccessViolationException)
        {
            Interlocked.Increment(ref droppedPacketCount);
            var consecutiveFailures = forwardingSendFailures.RecordFailure(normalizedMac);
            if (consecutiveFailures == 1 ||
                consecutiveFailures == ForwardingSendFailureTracker.ClientBypassThreshold)
            {
                EngineDiagnostics.Write(
                    "Forwarded packet injection failed; keeping the LAN control session alive",
                    new InvalidOperationException(
                        $"Device {normalizedMac}; consecutive send failures: {consecutiveFailures}.",
                        exception));
            }

            if (consecutiveFailures >= ForwardingSendFailureTracker.ClientBypassThreshold &&
                bypassedForwardingDevices.TryAdd(normalizedMac, 0))
            {
                forwardingPacer.ClearDevice(normalizedMac);
                EngineDiagnostics.WriteMessage(
                    "Repeated forwarding failures isolated to one device",
                    $"Device {normalizedMac} was removed from interception after " +
                    $"{consecutiveFailures} consecutive send failures. Its normal router path " +
                    "is being restored; other managed devices remain active.");
                _ = Task.Run(() => RestoreFailedClientAsync(normalizedMac));
            }

            return false;
        }
    }

    private async Task RestoreFailedClientAsync(string normalizedMac)
    {
        var clients = interceptedClients.Values
            .Where(pair => string.Equals(
                TrafficPolicy.NormalizeMac(pair.Value.ToString()),
                normalizedMac,
                StringComparison.OrdinalIgnoreCase))
            .ToArray();
        var activeProfile = profile;
        var activeGatewayMac = gatewayMac;
        if (clients.Length == 0 || activeProfile is null || activeGatewayMac is null)
        {
            return;
        }

        var failedAddresses = new List<IPAddress>();
        foreach (var client in clients)
        {
            var restored = false;
            for (var attempt = 0; attempt < 3 && !restored; attempt++)
            {
                if (arpDevice is null)
                {
                    failedAddresses.Add(client.Key);
                    break;
                }

                try
                {
                    SendRestoreFrames(client, activeProfile, activeGatewayMac);
                    restored = true;
                }
                catch (Exception exception)
                {
                    EngineDiagnostics.Write(
                        "Could not restore one IP mapping for an isolated device",
                        new InvalidOperationException(
                            $"Device {normalizedMac}; IP {client.Key}; attempt {attempt + 1}/3.",
                            exception));
                    if (attempt < 2)
                    {
                        await Task.Delay(80);
                    }
                }
            }

            if (restored)
            {
                interceptedClients.TryRemove(client.Key.ToString(), out _);
            }
            else
            {
                failedAddresses.Add(client.Key);
            }
        }

        if (failedAddresses.Count == 0)
        {
            RaiseStatus(
                $"Forwarding to device {normalizedMac} repeatedly failed. Its normal router path " +
                "was restored; other managed devices remain active.");
        }
        else
        {
            EngineDiagnostics.WriteMessage(
                "Some isolated-device ARP mappings remain pending restoration",
                $"Device {normalizedMac}; IPs: {string.Join(", ", failedAddresses)}.");
            RaiseStatus(
                $"Device {normalizedMac} was isolated after repeated forwarding failures, but " +
                $"some ARP mappings still need restoration: {string.Join(", ", failedAddresses)}.");
        }
    }

    private void SendForwardingPacket(byte[] bytes, bool isPaced = false)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        if (restoring)
        {
            return;
        }

        // Some Wi-Fi drivers allow a second Npcap handle to capture but reject
        // packet injection through it with ERROR_BAD_UNIT (20). The ARP handle
        // has already proven that it can inject on this adapter.
        var activeDevice = PacketInjectionPolicy.SelectHandle(arpDevice, forwardingDevice);
        var frames = PacketInjectionPolicy.PrepareFrames(bytes);
        if (frames.Count == 0)
        {
            return;
        }

        for (var index = 0; index < frames.Count; index++)
        {
            if (frames[index] is null)
            {
                throw new InvalidOperationException(
                    $"Packet normalization returned a null frame at segment {index + 1}/{frames.Count}.");
            }
        }

        if (!PacketInjectionPolicy.ShouldUseNativeSendQueue(
                isPaced,
                SendQueue.IsHardwareAccelerated))
        {
            // Rate-limited frames have already been paced by ForwardingPacer.
            // Send them directly instead of putting them through SharpPcap's
            // extension Add(byte[]) path, which can throw NullReferenceException.
            SendFramesIndividually(activeDevice, bytes.Length, frames);
            return;
        }

        lock (forwardingQueueSync)
        {
            if (restoring)
            {
                return;
            }

            if (nativeSendQueueDisabled)
            {
                SendFramesIndividually(activeDevice, bytes.Length, frames);
                return;
            }

            var queue = forwardingSendQueue ??=
                new SendQueue(ForwardingBatchPolicy.QueueCapacityBytes);
            for (var index = 0; index < frames.Count; index++)
            {
                var frame = frames[index] ??
                    throw new InvalidOperationException("Packet normalization returned a null frame.");
                try
                {
                    if (!queue.Add(frame))
                    {
                        FlushForwardingQueueCore();
                        if (nativeSendQueueDisabled)
                        {
                            SendFramesIndividually(
                                activeDevice,
                                bytes.Length,
                                frames.Skip(index).ToArray());
                            return;
                        }

                        queue = forwardingSendQueue ??=
                            new SendQueue(ForwardingBatchPolicy.QueueCapacityBytes);
                        if (!queue.Add(frame))
                        {
                            throw new InvalidOperationException(
                                $"Npcap send queue cannot fit a {frame.Length}-byte frame.");
                        }
                    }
                }
                catch (Exception exception) when (
                    exception is not OutOfMemoryException &&
                    exception is not AccessViolationException)
                {
                    nativeSendQueueDisabled = true;
                    EngineDiagnostics.Write(
                        "Npcap SendQueue.Add failed; disabling native batching for this session",
                        new InvalidOperationException(
                            $"Native queue Add failed at segment {index + 1}/{frames.Count}; " +
                            $"queue-null: {queue is null}; frame-null: {frame is null}; " +
                            $"frame-length: {frame?.Length ?? 0}; " +
                            $"buffered-bytes: {queue?.CurrentLength ?? 0}.",
                            exception));

                    // Preserve previously queued frames when possible, then send the
                    // current and remaining frames directly. A failed native queue must
                    // not terminate the whole control session.
                    try
                    {
                        FlushForwardingQueueCore();
                    }
                    catch (Exception flushException)
                    {
                        EngineDiagnostics.Write(
                            "Could not drain the native send queue before switching to direct injection",
                            flushException);
                    }

                    SendFramesIndividually(
                        activeDevice,
                        bytes.Length,
                        frames.Skip(index).ToArray());
                    return;
                }

                if (forwardingQueueStartedAt == 0)
                {
                    forwardingQueueStartedAt = Stopwatch.GetTimestamp();
                }

                if (queue.CurrentLength >= ForwardingBatchPolicy.FlushAtBytes)
                {
                    FlushForwardingQueueCore();
                }
            }
        }
    }

    private void SendFramesIndividually(
        LibPcapLiveDevice activeDevice,
        int capturedLength,
        IReadOnlyList<byte[]> frames)
    {
        for (var index = 0; index < frames.Count; index++)
        {
            if (restoring)
            {
                return;
            }

            var frame = frames[index];
            try
            {
                lock (arpSendSync)
                {
                    if (restoring)
                    {
                        return;
                    }

                    activeDevice.SendPacket(frame);
                }
            }
            catch (Exception exception)
            {
                var adapterName = profile?.Name ?? "unknown adapter";
                throw new InvalidOperationException(
                    $"Npcap rejected a forwarded frame on '{adapterName}' " +
                    $"(captured {capturedLength} bytes, sending {frame.Length} bytes, " +
                    $"segment {index + 1}/{frames.Count}): {exception.Message}",
                    exception);
            }
        }
    }

    private void FlushForwardingQueueIfDue()
    {
        lock (forwardingQueueSync)
        {
            var queue = forwardingSendQueue;
            if (queue is null || queue.CurrentLength == 0 || forwardingQueueStartedAt == 0)
            {
                return;
            }

            var age = Stopwatch.GetElapsedTime(forwardingQueueStartedAt);
            if (ForwardingBatchPolicy.ShouldFlush(queue.CurrentLength, age))
            {
                FlushForwardingQueueCore();
            }
        }
    }

    private void FlushForwardingQueue()
    {
        lock (forwardingQueueSync)
        {
            FlushForwardingQueueCore();
        }
    }

    private void FlushForwardingQueueCore()
    {
        var queue = forwardingSendQueue;
        if (queue is null || queue.CurrentLength == 0)
        {
            return;
        }

        forwardingSendQueue = null;
        forwardingQueueStartedAt = 0;
        try
        {
            var activeDevice = PacketInjectionPolicy.SelectHandle(arpDevice, forwardingDevice);
            var expectedLength = queue.CurrentLength;
            int sentLength;
            lock (arpSendSync)
            {
                sentLength = queue.Transmit(activeDevice, SendQueueTransmitModes.Normal);
            }

            if (sentLength != expectedLength)
            {
                throw new InvalidOperationException(
                    $"Npcap forwarded {sentLength} of {expectedLength} queued bytes.");
            }
        }
        catch (Exception exception) when (
            !restoring &&
            controlling &&
            exception is not OutOfMemoryException &&
            exception is not AccessViolationException)
        {
            // A native batch may be partially transmitted, so never replay it.
            // Disable batching and keep the session alive; future packets use
            // individual injection, where failures can be isolated per device.
            nativeSendQueueDisabled = true;
            Interlocked.Increment(ref droppedPacketCount);
            EngineDiagnostics.Write(
                "Npcap native send queue transmit failed; continuing with direct packet injection",
                exception);
            RaiseStatus(
                "A temporary Npcap batch-send error occurred. Native batching is disabled for " +
                "this session; managed-device control remains active.");
        }
        finally
        {
            queue.Dispose();
        }
    }

    private void DisposeForwardingQueue()
    {
        lock (forwardingQueueSync)
        {
            forwardingSendQueue?.Dispose();
            forwardingSendQueue = null;
            forwardingQueueStartedAt = 0;
        }
    }

    private async Task AwaitBackgroundTaskAsync()
    {
        if (backgroundTask is null)
        {
            return;
        }

        try
        {
            await backgroundTask;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            RaiseStatus(
                $"Forwarding stopped unexpectedly; restoring network: {exception.Message}");
        }
    }

    private static bool IsZeroOrBroadcast(PhysicalAddress address)
    {
        var bytes = address.GetAddressBytes();
        return bytes.All(value => value == 0) || bytes.All(value => value == 0xff);
    }

    private void HandleBackgroundFailure(string source, Exception exception)
    {
        EngineDiagnostics.Write(source, exception);
        var failure = $"{source}: {exception.Message}";
        Interlocked.CompareExchange(ref backgroundFailure, failure, null);
        RaiseStatus($"{failure}; restoring the network.");
        engineCancellation?.Cancel();
        _ = Task.Run(StopAsync);
    }

    private void PublishDeviceIdentityLearned(DeviceIdentityLearnedEventArgs eventArgs)
    {
        try
        {
            DeviceIdentityLearned?.Invoke(this, eventArgs);
        }
        catch (Exception exception)
        {
            EngineDiagnostics.Write("Device identity notification handler failed", exception);
        }
    }

    private void PublishDeviceDomainObserved(DeviceDomainObservedEventArgs eventArgs)
    {
        try
        {
            DeviceDomainObserved?.Invoke(this, eventArgs);
        }
        catch (Exception exception)
        {
            EngineDiagnostics.Write("Domain activity notification handler failed", exception);
        }
    }

    private void RaiseStatus(string message)
    {
        try
        {
            StatusChanged?.Invoke(this, message);
        }
        catch (Exception exception)
        {
            EngineDiagnostics.Write("Status notification handler failed", exception);
        }
    }

    private void RaiseStateChanged(
        bool isRunning,
        string statusMessage,
        string? failureMessage = null)
    {
        try
        {
            StateChanged?.Invoke(
                this,
                new PcapEngineStateChangedEventArgs(
                    isRunning,
                    statusMessage,
                    failureMessage));
        }
        catch (Exception exception)
        {
            EngineDiagnostics.Write("Engine state notification handler failed", exception);
        }
    }
}
