<p align="center">
  <img src="docs/images/app-256.png" width="96" alt="VR Air Bridge Hotspot icon">
</p>

# VR Air Bridge Hotspot

**English** · [简体中文](docs/README.zh-CN.md) · [日本語](docs/README.ja.md) · [한국어](docs/README.ko.md)

[![Release](https://img.shields.io/github/v/release/AlanBacker/VR-AirBridge-Hotspot?label=download)](https://github.com/AlanBacker/VR-AirBridge-Hotspot/releases/latest)
[![Build](https://github.com/AlanBacker/VR-AirBridge-Hotspot/actions/workflows/build.yml/badge.svg)](https://github.com/AlanBacker/VR-AirBridge-Hotspot/actions/workflows/build.yml)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue)](LICENSE)

Turns the D-Link DWA-F18 (Meta's "VR Air Bridge", Realtek RTL8852AU) into a standalone 5 GHz / 80 MHz / Wi-Fi 6 / 2×2 hotspot for streaming PC VR to a Quest.
No Meta software is needed, and the PC's own Wi-Fi stays connected.

<p align="center">
  <img src="docs/images/simple-en-dark.png" width="900" alt="Simple view: two devices connected, waiting for a device, and the settings page">
</p>

## Features

- **Simple view**: one power button with the hotspot's name, password and connected devices. Every panel and setting is in the detailed view.
- **Hotspot check**: reads channel, width, protocol and spatial streams from the hotspot's real beacon (needs a second Wi-Fi adapter).
- **Own DHCP and NAT**: devices get an address and internet without relying on Windows ICS.
- **Direct mode** (the default): the app starts the hotspot through the Wi-Fi service itself, without Windows' connection sharing. So it is not affected when that is stuck (every hotspot switched off a second after it starts, until the PC is restarted), and you can choose the 5 GHz channel. Windows' Mobile hotspot is still there for WPA3 and for keeping the hotspot on after the app exits.
- **Internet switch**: turn off *Let devices use the internet* for LAN only; streaming keeps working.
- **Bundled driver**: *Install driver* restores the driver that Meta's uninstaller removes.
- **Channel panel**: nearby 5 GHz networks per 80 MHz block.
- **Performance**: in direct mode the channel setting *Least busy* picks the emptiest 5 GHz block from a scan of nearby Wi-Fi. *Beamforming* focuses the signal on the connected device, and the *Latency test* sends 200 pings to the headset.
- **Experimental options** (they can break local radio rules; use is your own responsibility): no transmit power limit, adaptivity off, and the radar (DFS) channels 100–128 in direct mode. The adapter does not detect radar.
- **Watchdog and tray**: a dropped hotspot is restarted, and the app keeps running in the tray.
- **USB 3 mode**: runs the adapter as a USB 3 device for higher bitrates, on by default. If a USB socket cannot hold it, the app goes back to USB 2.0 by itself.
- **Join help**: the device list says why a phone could not join (wrong password, dropped right after joining, no address). **Join by QR** shows a code to scan instead of typing the password.
- **Updates**: checks GitHub for a new version once a day. **Update now** downloads it, verifies its SHA-256 and restarts in seconds while the hotspot stays on.
- **One-click tools**: *One-click optimize*, *Repair network*, *Revert / uninstall*.
- **4 languages** (English, 简体中文, 日本語, 한국어), dark and light themes.

## Requirements

- Windows 10 2004 or later, or Windows 11, 64-bit.
- The D-Link DWA-F18, plus a second adapter (Wi-Fi or Ethernet) that keeps the PC online.
- Administrator rights.

## Quick start

1. Download `VRAirBridgeHotspot-Setup.exe` from [Releases](https://github.com/AlanBacker/VR-AirBridge-Hotspot/releases) and install it, or take the portable `VRAirBridgeHotspot.exe` (single file). If SmartScreen appears, click **More info → Run anyway** (both are unsigned).
2. Run it and confirm the administrator prompt.
3. Plug in the DWA-F18; if it has no driver, click **Install driver**.
4. The first run sets the name `AirBridge-XXXX` and a random password. To change them, click the pencil next to the name.
5. Click the power button and connect the headset (it gets `192.168.137.100–199`). Then pick this PC in your streaming app (Virtual Desktop, Steam Link, …).

The button in the top right corner opens the detailed view with every panel and setting.

To remove it, uninstall it in **Settings → Apps**; it undoes its system changes first. With the portable exe, click **Revert / uninstall**, then delete the exe.

<table>
  <tr>
    <td align="center" width="50%"><img src="docs/images/start-en-light.png" alt="Get started page, light theme"><br>Setup</td>
    <td align="center" width="50%"><img src="docs/images/perf-en-dark.png" alt="Detailed view: hotspot running on channel 44, Performance section open"><br>Detailed view</td>
  </tr>
  <tr>
    <td align="center"><img src="docs/images/channel-en-dark.png" alt="Channel panel"><br>Channel</td>
    <td align="center"><img src="docs/images/traymenu-en-dark.png" alt="Tray menu"><br>Tray</td>
  </tr>
  <tr>
    <td align="center"><img src="docs/images/qr-en-dark.png" alt="Join by QR dialog"><br>Join by QR</td>
    <td align="center"><img src="docs/images/update-en-light.png" alt="Update banner and About section"><br>Update</td>
  </tr>
</table>

## Settings

Settings live in `%LocalAppData%\VRAirBridgeHotspot\config.json` (logs too), and most can be changed in the app. Files that v1.0.2 and earlier kept next to the exe move there on the first start. After editing the file by hand, click **Save & apply** or restart the app.

| Key | Default | Meaning |
|---|---|---|
| `ssid` | `AirBridge-XXXX` | Hotspot name (XXXX = last 4 digits of the dongle's MAC) |
| `password` | random, 12 chars | Hotspot password, 8–63 ASCII characters |
| `band` | `5GHz` | `5GHz`, `2.4GHz` or `Auto` |
| `internet.allow` | `true` | `false` = LAN only |
| `usb3` | `true` | `false` = always run the adapter as a USB 2.0 device |
| `engine` | `auto` | What starts the hotspot: `direct` = direct mode, `windows` = Windows' Mobile hotspot, `auto` = direct mode; Windows' Mobile hotspot for WPA3, for *Keep the hotspot on after exit*, or when direct mode cannot start |
| `channel.direct` | `0` | 5 GHz channel in direct mode (`0` = the adapter chooses, `-1` = least busy) |
| `tweaks.beamforming` | `false` | `true` = beamforming on |
| `tweaks.riskAccepted` | `false` | `true` = experimental options on. Only then do `tweaks.noPowerLimit`, `tweaks.noAdaptivity`, `tweaks.dfs` (radar channels 100–128) and `tweaks.extra` count |
| `tweaks.extra` | `{}` | Other settings of the adapter's driver, as `"name": "number"`. Used only while `tweaks.riskAccepted` is `true`; a removed entry gets its old value back. Some settings can take the adapter outside your country's radio rules, which is your responsibility |
| `dhcp.*` | `auto`, `.100`–`.199`, 12 h | When the app serves DHCP (`auto` / `always` / `off`), pool, lease, fallback DNS |
| `nat.*` | `auto`, `VRAirBridgeNat` | NAT mode (`auto` / `off`) and WinNAT name |
| `ui.language` | `auto` | `en`, `zh-CN`, `ja`, `ko`; `auto` follows Windows |
| `ui.theme` | `system` | `dark`, `light`; `system` follows Windows |
| `ui.simple` | `true` | `false` = open in the detailed view |
| `update.autoCheck` | `true` | `false` = no automatic update check (**Check for updates** in About still works) |

## Command line

It is a window app: to see output and exit codes, run `start /wait VRAirBridgeHotspot.exe <option>` in an administrator Command Prompt.

| Option | Effect |
|---|---|
| `--diag [file]` | Saves diagnostics (no passwords) to a file, in the data folder by default, and exits |
| `--driver-status` | Driver state; exit code 0 installed, 1 plugged in without driver, 2 not plugged in, 3 query failed |
| `--install-driver` | Installs the bundled driver |
| `--internet on\|off` | Allows or blocks internet for connected devices, instantly if the app is running |
| `--lang xx` | Uses `en`, `zh-CN`, `ja` or `ko` for this run only |
| `--uninstall` | Undoes the app's system changes (same as *Revert / uninstall*) |

## Troubleshooting

- **Headset gets 169.254.x.x**: click **Repair network** (it handles the Hyper-V *Default Switch*); a third-party firewall such as Kaspersky must trust the hotspot network.
- **iPhone says "Unable to join"**: read the hint in the device list first. Usually it helps to tap *Forget This Network* on the iPhone and join again with **Join by QR**. If it still drops at once, turn off *Private Wi-Fi Address* for this network or try 2.4 GHz.
- **Hotspot on the wrong adapter**: the app detects it by MAC address and moves it to the DWA-F18 without touching the adapter that keeps the PC online.
- **Not full speed (2.4 GHz or 20 MHz)**: set **Band** to 5 GHz, run **One-click optimize**, replug the dongle and start again.
- **Driver gone after uninstalling Meta software**: click **Install driver**.
- **Picking a channel**: choose one of 36–48 or 149–161 under *Direct-mode channel*. Windows' Mobile hotspot picks its own. *Pin to network* was removed in 1.0.5 because it made the adapter reset itself.
- **"Windows' connection sharing is stuck"**: a fault inside Windows that only a restart of the PC clears. The app switches to direct mode by itself and the hotspot works as usual (security is WPA2, and the hotspot ends when the app exits).
- **"The D-Link keeps restarting"**: unplug the adapter, wait 5 seconds and plug it back in. Restarting the PC does not help. With USB 3 mode on, that socket cannot hold USB 3: use another USB 3 socket and switch the mode on again.
- **VPN drops while the hotspot is on**: the hotspot shares the internet through Windows ICS, so full-tunnel VPNs such as WireGuard (Windscribe and others) may lose their connection. The app warns before starting; disconnect the VPN or stop the hotspot. Accelerators that only route game traffic, such as UU, are not affected.
- **Headset does not rejoin by itself**: with *LAN only*, Android finds no internet on the hotspot and stops joining it automatically. Select the hotspot in the headset's Wi-Fi list again.

## Privacy

Everything runs locally and there is no telemetry. The app only contacts GitHub: to check for updates (can be turned off in **About**) and to download one when you click **Update now**.

`config.json` stores the hotspot password in plain text. It stays in your user profile, so the exe can be shared as is. Diagnostics leave out passwords but list nearby Wi-Fi names.

## Build

Requires the .NET 9 SDK; the second line builds `dist/VRAirBridgeHotspot-Setup.exe` with [Inno Setup 6](https://jrsoftware.org/isinfo.php).

```
dotnet publish src/VRAirBridge.App/VRAirBridge.App.csproj -c Release -o dist
iscc installer/VRAirBridgeHotspot.iss
```

## License

MIT, see [LICENSE](LICENSE). The bundled Realtek/D-Link driver (1.27.831.2023, WHQL-signed) is redistributed unmodified; it is © Realtek and not covered by the MIT license.

Design language from [VRChat DLSS5 Cam](https://github.com/AlanBacker/VRChat-DLSS5-Cam); icons by [Lucide](https://lucide.dev) (ISC).
