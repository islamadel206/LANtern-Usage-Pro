<p align="center">
  <img src="assets/lantern-control-social-preview.png" alt="SentryLAN Control — local network visibility and control" width="100%">
</p>

# SentryLAN Control — Open-Source SelfishNet Alternative for Windows and Linux

<a href="https://github.com/islamadel206/LANtern-Usage-Pro/releases/latest"><img alt="Release v0.4.4" src="https://img.shields.io/badge/release-v0.4.4-C51B3A?style=flat-square"></a>
<a href="LICENSE"><img alt="MIT License" src="https://img.shields.io/badge/license-MIT-C51B3A?style=flat-square"></a>
<img alt="C#" src="https://img.shields.io/badge/language-C%23-239120?style=flat-square&amp;logo=csharp">
<img alt=".NET 8" src="https://img.shields.io/badge/.NET-8.0-512BD4?style=flat-square&amp;logo=dotnet">
<img alt="Windows 10 and 11" src="https://img.shields.io/badge/Windows-10%20%7C%2011-0078D4?style=flat-square&amp;logo=windows11">
<img alt="Linux beta" src="https://img.shields.io/badge/Linux-beta-FCC624?style=flat-square&amp;logo=linux&amp;logoColor=black">

SentryLAN Control is an open-source SelfishNet, EvilLimiter, and NetCut
alternative for Windows and Linux. It is a router-independent desktop
application for discovering, monitoring, and controlling devices on a local
IPv4 network. It combines live per-device bandwidth monitoring, download and
upload limits, internet pause controls, visited-domain metadata, and per-device
domain rules without requiring access to the router's administration dashboard.

If you are looking for a maintained SelfishNet, EvilLimiter, or NetCut
alternative with a modern desktop interface, SentryLAN Control is built for that
use case.

> [!IMPORTANT]
> SentryLAN Control for Windows `v0.4.4` keeps the connected-device table and each device's
> download/upload limits together on the Overview dashboard. Speed caps are entered
> in **Mbps** (5 means 5 megabits per second) and are scheduled independently for
> each device and direction. The compact layout includes search, filters, sorting,
> device details and daily use. Clicking the window's **X** hides SentryLAN in the
> notification area beside the clock; click its icon to restore it or choose
> **Exit** to stop control and close safely. The Linux AppImage remains
> a separate upstream beta; **macOS is not supported.**

## Features

- Discover devices connected to the same IPv4 local network. The customized Windows build selects active Wi-Fi interfaces only.
- Resolve device names using DHCP, reverse DNS, NetBIOS, and mDNS information.
- Remember device names, aliases, and rules between application launches.
- Display live per-device download and upload speeds.
- Show the actual connected Wi-Fi SSID and access-point BSSID on Windows, alongside the physical adapter description and local network addresses.
- Keep a ten-minute network activity chart with 2.5-second samples.
- Apply independent per-device download and upload caps in `Mbps` (5 means 5 megabits per second; 0 means unlimited). Values are still stored internally as KB/s, so existing saved rules are preserved.
- Keep the connected-device list and each device's download/upload limit editors together on the Overview dashboard. The table scrolls internally when there are many devices or a narrow window.
- Show a clear device type icon and label, today's traffic total, and a compact details dialog from each device row.
- Search devices by name, device type, IP address or MAC address; filter by online state, pause state, active speed limits or mobile/tablet; sort by name, download speed, upload speed or today's usage.
- Resize the device table to fit small device counts and retain an internal scroll area for larger networks.
- Notify once when a device reaches its daily, weekly or monthly data quota, with the quota action shown in the notification.
- Schedule speed-limited packets with a bounded per-device, per-direction queue instead of dropping every packet that arrives while a token bucket is empty. The scheduler flushes each accepted frame at its due rate; queues are bounded to avoid unbounded memory growth.
- Apply speed caps, pauses, data quotas and domain rules only to the selected devices. Devices with no active rule remain on their normal router-to-client path and are not redirected through the controller PC.
- Keep whole-network usage monitoring as an explicit opt-in: **Monitor usage for every device**. It is off by default because enabling it redirects all client traffic through the controller PC and can reduce throughput depending on the Wi-Fi adapter and driver.
- Batch unpaced Windows packet injection through Npcap's native send queue where supported (64 KiB batch threshold, 5 ms maximum batch age). Rate-limited frames are injected individually at the due time selected by the pacer, avoiding SharpPcap's `SendQueue.Add(byte[])` path. If native queue insertion fails, batching is disabled for the remainder of that session and packet injection falls back to individual sends. Capture is filtered to IPv4 Ethernet traffic using the controller adapter MAC, with larger kernel buffers for bursts.

- Save bounded forwarding diagnostics, including full exception stack traces and the selected Npcap send path, under `%LOCALAPPDATA%\\LANternControl\\logs\\engine.log`; malformed empty capture records are skipped instead of terminating the forwarding loop.
- Hide the main window to the notification area with the **X** button; left-click the tray icon to restore, or select **Exit** in its context menu to stop control and close safely.
- The tray menu's **Exit** command saves settings and usage history, stops active LAN control, and then closes the application.
- Use adaptive increments: speed caps step by 0.2 Mbps below 10 Mbps and 1 Mbps at or above 10 Mbps; quotas step by 0.1 GB below 10 GB, 1 GB below 100 GB, and 10 GB from 100 GB upward.
- Pause and restore a device's IPv4 internet connection.
- Observe domains through DNS queries, TLS server names, and plain HTTP host
  headers without decrypting private HTTPS content.
- Block domains for individual devices, including presets for common services.
- Restore normal client and router ARP mappings when control stops.
- Check GitHub Releases for platform-specific optional updates.
- Install Windows through an MSI or portable ZIP, or run Linux through an
  AppImage with a one-time graphical privilege setup.

## Screenshots

The screenshots below use synthetic demo data and do not contain information
from a real network.

### Network overview

![SentryLAN Control network overview](assets/screenshots/overview.png)

### Visited domains

![SentryLAN Control visited domains](assets/screenshots/visited-domains.png)

### Domain rules

![SentryLAN Control domain rules](assets/screenshots/domain-rules.png)

## Requirements

### Windows

- Windows 10 or Windows 11, x64.
- Administrator access.
- [Npcap](https://npcap.com/#download) installed on the controller computer.
  WinPcap API-compatible mode is recommended for compatibility.

SentryLAN Control does not include or redistribute Npcap. Install Npcap separately
from its official website, then restart SentryLAN Control.

### Linux beta

- A 64-bit x86 Linux desktop. Linux Mint and Ubuntu are the primary tested
  distributions; other modern distributions may work.
- Polkit with `pkexec` for the one-time graphical administrator prompt.
- An AppImage-compatible environment. A FUSE-free launch fallback is included.

The Linux AppImage bundles the .NET runtime, Avalonia graphics libraries, and
libpcap. On first launch, it installs a protected payload under
`/opt/lantern-control/0.1.0` and grants only `CAP_NET_RAW` and `CAP_NET_ADMIN`.
The desktop interface continues to run as the normal user.

### Network

- The Windows Usage Pro build uses Wi-Fi only; the controller and target devices must be on the same IPv4 broadcast network. Linux upstream builds may use other supported interfaces.
- A stable connection is required. Ethernet is recommended. If Wi-Fi is used,
  keep the controller near the router and prefer 5 GHz when possible.

## Installation

Download the Windows installer or portable ZIP from [LANtern Usage Pro Releases](https://github.com/islamadel206/LANtern-Usage-Pro/releases/latest).

### Windows installer

1. Download `SentryLAN-Control-Setup-v0.4.4.msi`.
2. Run the setup program.
3. Choose the installation folder and whether to create Start Menu or desktop
   shortcuts.
4. Launch SentryLAN Control and accept the Administrator prompt.

### Windows portable version

1. Download `SentryLAN-Control-v0.4.4-win-x64.zip`.
2. Extract the complete archive to a folder where it can remain.
3. Run `SentryLAN Control.exe` as Administrator from that folder. Keep the
   extracted files together; no application installation is required.

### Linux AppImage beta (upstream project)

1. Download `LANtern-Control-v0.1.0-x86_64.AppImage` from the [upstream LANtern project](https://github.com/humane125/LANtern-Control/releases/latest).
2. Make it executable through **Properties > Permissions > Allow executing file
   as program**, or run:

   ```bash
   chmod +x LANtern-Control-v0.1.0-x86_64.AppImage
   ```

3. Double-click the AppImage, or start it from a terminal:

   ```bash
   ./LANtern-Control-v0.1.0-x86_64.AppImage
   ```

4. Approve the graphical administrator prompt on first launch. Later launches
   of the same payload do not require another password.
5. If FUSE is unavailable, use:

   ```bash
   APPIMAGE_EXTRACT_AND_RUN=1 ./LANtern-Control-v0.1.0-x86_64.AppImage
   ```

Click **Stop & restore** before changing networks or disconnecting the selected
adapter. The window's **X** only hides the app to the tray; use **Exit** from
the tray menu when you really want to close LANtern.

## How to use

1. On Windows, launch SentryLAN Control as Administrator. On Linux, open the
   configured AppImage normally after completing its one-time setup.
2. On the customized Windows build, select the Wi-Fi network by its real SSID. The detail line shows the physical adapter model, local IP, gateway and BSSID. Confirm it is the network you intend to manage.
3. Click **Start control** and wait for connected devices to appear.
4. On the same Overview page, use each device's **Download limit** and
   **Upload limit** fields. Enter a value directly or use the high-contrast
   arrows inside the field. Holding an arrow repeats the adjustment; `0`
   means unlimited.
5. Use the **Internet** switch to pause or restore a device's connection.
6. Click **Refresh devices** when you want a fresh scan.
7. Open **Visited domains** to inspect the destination domains LANtern can
   observe for each device.
8. Add individual domain rules or use a service preset to block domains for a
   selected device.
9. Click **Stop & restore** before changing adapters, leaving the network, or
   shutting down the controller computer.
10. Click **X** to keep LANtern running in the tray. Click the tray icon to
    restore the window, or right-click it and choose **Exit** to shut down.

Settings, saved device identities, and rules are stored locally in:

```text
Windows: %LOCALAPPDATA%\LANternControl\settings.json
Linux:   ~/.local/share/LANternControl/settings.json
```

LANtern also maintains `settings.backup.json` beside the primary file so a
temporary file lock or interrupted update cannot replace saved device names,
limits, presets, or domain rules with an empty configuration.

No router username or password is required, and LANtern does not permanently
change the router configuration.

## Data usage and quotas

The **Data usage** page keeps a per-device history of the data LANtern forwarded
(download + upload, counted at the IP layer) and shows it per day, week and month,
with a daily chart for one device or for the whole network.

- Set a **daily, weekly and/or monthly allowance in GB** per device (`0` = unlimited).
- When a quota is used up the device is either **cut off** or **slowed down** to a
  speed you choose ("Slow down instead of cut").
- Raising a quota or the next day/week/month lifts the restriction automatically.
- Choose which day your week starts on (default Saturday) and the day your
  internet package renews (default the 1st).
- History is stored in `usage.json` (with `usage.backup.json`) beside `settings.json`.
  Quotas are stored in `settings.json`. 1 GB is counted as 1024 MB.

Limits: usage is only counted, and quotas only enforced, while LANtern control is
running; IPv4 only; a device that leaves the LAN's ARP path (guest network, ARP
protection) is not controlled. Devices that rotate their private MAC are
re-recognised by their DHCP name and keep their history and quota.

## Domain visibility and blocking

LANtern can identify many destination domains, but it does not decrypt HTTPS,
read searches, inspect messages, or view private page contents. Domain blocking
is best effort because applications may use cached connections, several CDN
domains, or encrypted protocols.

The following can hide domains or bypass domain-based rules:

- VPNs, Tor, and proxy applications.
- Encrypted DNS such as DoH or DoT.
- TLS Encrypted Client Hello (ECH).
- QUIC/HTTP3 and cached or already-open connections.
- Applications that use direct IP addresses or frequently changing domains.

## Network compatibility

LANtern operates on the local IPv4 network rather than through a router-specific
API, so it can work with many ordinary home routers. It cannot be guaranteed on
every network or adapter.

- IPv6 traffic is not controlled in this release.
- Guest Wi-Fi or client isolation can prevent discovery and control.
- Dynamic ARP inspection or other ARP protection can block interception.
- Devices behind another router or NAT are not on the same broadcast LAN.
- Some Wi-Fi drivers do not reliably support packet capture or injection.
- While a device is redirected, the controller computer becomes part of its
  traffic path. A weak controller connection can reduce speed or increase
  latency for that device.
- The controller must remain awake and connected while rules are active.

## Troubleshooting

### Npcap is not detected

Install the latest version from the [official Npcap download page](https://npcap.com/#download),
enable WinPcap API-compatible mode if offered, and restart SentryLAN Control.

### Devices do not appear

- Confirm that the correct adapter is selected.
- Make sure the controller and devices are on the same normal LAN, not an
  isolated guest network.
- Run SentryLAN Control as Administrator.
- Click **Refresh devices** and allow the discovery scan to finish.

### A device loses connectivity

Click **Stop & restore** and wait for the application to repair the normal ARP
mappings. If connectivity does not return, reconnect the affected device to
Wi-Fi or disable and re-enable its network adapter.

## Building from source

Both applications require the .NET 8 SDK. The WiX 5 SDK used to produce the
Windows MSI is restored automatically by `dotnet`.

```powershell
dotnet test .\tests\Lantern.Core.Tests\Lantern.Core.Tests.csproj
dotnet test .\tests\Lantern.App.Tests\Lantern.App.Tests.csproj
.\scripts\publish.ps1
```

The publishing script creates the complete self-contained Windows application folder in
`release`, then creates a portable ZIP and MSI installer in `outputs`.

The Linux AppImage is built from the Avalonia project and the packaging scripts
under `packaging/linux`. The reproducible compatibility image uses Ubuntu 20.04.

The AppImage uses gzip/zlib compression for compatibility with AppImageLauncher
2.2.0 and the current AppImage runtime. Building requires `squashfs-tools`, which
is included in `packaging/linux/Dockerfile.appimage`.

```bash
dotnet test ./tests/Lantern.Linux.Tests/Lantern.Linux.Tests.csproj -c Release
dotnet publish ./src/Lantern.Linux/Lantern.Linux.csproj -c Release -r linux-x64 --self-contained true
./packaging/linux/build-appimage.sh 0.1.0
```

## License

SentryLAN Control is open-source software released under the [MIT License](LICENSE).

## Responsible use

Use SentryLAN Control only on networks and devices that you own or are authorized
to administer. Pausing, limiting, monitoring, or blocking another person's
traffic without permission may violate policies or local laws.

## Feedback and bug reports

If you find a problem, [open a GitHub issue](https://github.com/humane125/LANtern-Control/issues)
and include the LANtern version, operating system and distribution, adapter
type, capture-library version, router model, and steps needed to reproduce it.

---

**This project was vibecoded so you can expect bugs please leave an issue if you find any**
