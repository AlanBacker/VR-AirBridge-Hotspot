<p align="center">
  <img src="images/app-256.png" width="96" alt="VR Air Bridge 热点图标">
</p>

# VR Air Bridge 热点

[English](../README.md) · **简体中文** · [日本語](README.ja.md) · [한국어](README.ko.md)

[![Release](https://img.shields.io/github/v/release/AlanBacker/VR-AirBridge-Hotspot?label=download)](https://github.com/AlanBacker/VR-AirBridge-Hotspot/releases/latest)
[![Build](https://github.com/AlanBacker/VR-AirBridge-Hotspot/actions/workflows/build.yml/badge.svg)](https://github.com/AlanBacker/VR-AirBridge-Hotspot/actions/workflows/build.yml)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue)](../LICENSE)

将 D-Link DWA-F18（Meta 的“VR Air Bridge”，Realtek RTL8852AU）用作独立的 5 GHz / 80 MHz / Wi-Fi 6 / 2×2 热点，用于向 Quest 串流 PC VR。
无需 Meta 的软件，不占用电脑自身的 Wi-Fi。

<p align="center">
  <img src="images/zh-CN/simple-zh-CN-dark.png" width="900" alt="简洁视图：已连接 2 台设备、等待连接、设置页">
</p>

## 功能

- **简洁视图**：一个开关按钮，以及热点名称、密码和已连接的设备。全部面板和设置在详细视图中。
- **热点检测**：从热点实际发出的信标读取信道、带宽、协议和空间流（需要另一块无线网卡）。
- **内置 DHCP 和 NAT**：不依赖 Windows 的网络共享（ICS）。
- **直连模式**（默认）：软件直接通过系统的 Wi-Fi 服务开启热点，不经过 Windows 的网络共享，因此不受其故障影响（热点开启一两秒后被关闭，只能重启电脑），并可指定 5 GHz 信道。需要 WPA3 或退出软件后保持热点开启时，仍可使用 Windows 移动热点。
- **互联网开关**：关闭“允许设备上网”后仅局域网可用，不影响串流。
- **内置驱动**：Meta 的卸载程序会删除网卡驱动，点击“安装驱动”恢复。
- **信道面板**：按 80 MHz 块列出附近的 5 GHz 网络。
- **性能**：直连模式下信道选“最空闲”，软件按附近 Wi-Fi 的扫描结果选最空的 5 GHz 频段。“波束成形”将信号集中发往已连接的设备，“延迟测试”向头显发送 200 次 ping。
- **实验功能**（可能违反当地无线电法规，由使用者自行负责）：解除发射功率限制、关闭信道避让，直连模式可用雷达 (DFS) 信道 100–128。网卡不检测雷达。
- **自动恢复和托盘**：热点断开后自动重开；关闭窗口后在托盘中运行。
- **USB 3 模式**：网卡以 USB 3 方式工作，可使用更高码率，默认开启。接口无法稳定使用 USB 3 时自动改用 USB 2.0。
- **连接诊断**：设备列表显示手机无法连接的原因（密码错误、连接后立即断开、未获得地址）。“扫码连接”提供二维码，无需输入密码。
- **自动更新**：每天检查一次 GitHub 上的新版本。“立即更新”下载并校验 SHA-256，数秒内重启，热点保持开启。
- **一键工具**：一键优化、修复网络、还原 / 卸载。
- **4 种界面语言**（English、简体中文、日本語、한국어），深色 / 浅色主题。

## 系统要求

- Windows 10 2004 及以上或 Windows 11，64 位。
- D-Link DWA-F18，以及一块供电脑上网的网卡（Wi-Fi 或有线）。
- 管理员权限。

## 快速开始

1. 从 [Releases](https://github.com/AlanBacker/VR-AirBridge-Hotspot/releases) 下载 `VRAirBridgeHotspot-Setup.exe` 并安装，或使用便携版 `VRAirBridgeHotspot.exe`（单文件）。出现 SmartScreen 提示时，点击“更多信息”→“仍要运行”（两者均无数字签名）。
2. 运行软件，在管理员确认窗口中点击“是”。
3. 插入 DWA-F18；提示未安装驱动时点击“安装驱动”。
4. 首次运行自动设置热点名称 `AirBridge-XXXX` 和随机密码。点击名称右侧的编辑按钮可修改。
5. 点击开关按钮，在头显的 Wi-Fi 中连接该热点（地址为 `192.168.137.100–199`），然后在串流软件（Virtual Desktop、Steam Link 等）中选择这台电脑。

右上角的按钮可切换到详细视图，其中有全部面板和设置。

卸载：在“设置 → 应用”中卸载，软件会先撤销对系统的改动。便携版先点击“还原 / 卸载”，再删除 exe。

<table>
  <tr>
    <td align="center" width="50%"><img src="images/zh-CN/start-zh-CN-light.png" alt="“开始使用”页，浅色主题"><br>开始使用</td>
    <td align="center" width="50%"><img src="images/zh-CN/perf-zh-CN-dark.png" alt="详细视图：热点运行在信道 44，已展开“性能”"><br>详细视图</td>
  </tr>
  <tr>
    <td align="center"><img src="images/zh-CN/channel-zh-CN-dark.png" alt="信道卡片"><br>信道</td>
    <td align="center"><img src="images/zh-CN/traymenu-zh-CN-dark.png" alt="托盘菜单"><br>托盘</td>
  </tr>
  <tr>
    <td align="center"><img src="images/zh-CN/qr-zh-CN-dark.png" alt="“扫码连接”对话框"><br>扫码连接</td>
    <td align="center"><img src="images/zh-CN/update-zh-CN-light.png" alt="更新横幅和“关于”"><br>更新</td>
  </tr>
</table>

## 设置

设置和日志保存在 `%LocalAppData%\VRAirBridgeHotspot\`，设置文件为 `config.json`，大部分选项可在界面中修改。v1.0.2 及更早版本保存在 exe 同目录的文件，首次启动时自动迁移。手动编辑后，点击“保存并应用”或重启软件。

| 键 | 默认值 | 含义 |
|---|---|---|
| `ssid` | `AirBridge-XXXX` | 热点名称（XXXX 是网卡 MAC 地址后 4 位） |
| `password` | 随机 12 位 | 热点密码，8–63 位英文字母、数字或符号 |
| `band` | `5GHz` | `5GHz` / `2.4GHz` / `Auto` |
| `internet.allow` | `true` | `false` = 仅局域网 |
| `usb3` | `true` | `false` = 网卡固定用 USB 2.0 |
| `engine` | `auto` | 热点模式：`direct` = 直连模式，`windows` = Windows 移动热点，`auto` = 使用直连模式；加密为 WPA3、开启“退出时保持热点开启”或直连无法启动时使用 Windows 移动热点 |
| `channel.direct` | `0` | 直连模式的 5 GHz 信道（`0` = 自动，`-1` = 最空闲） |
| `tweaks.beamforming` | `false` | `true` = 开启波束成形 |
| `tweaks.riskAccepted` | `false` | `true` = 启用实验功能。此时 `tweaks.noPowerLimit`、`tweaks.noAdaptivity`、`tweaks.dfs`（雷达信道 100–128）和 `tweaks.extra` 才生效 |
| `tweaks.extra` | `{}` | 网卡驱动的其他设置，格式 `"名称": "数值"`。仅在 `tweaks.riskAccepted` 为 `true` 时生效；删除条目后恢复原值。部分设置可能使网卡超出所在地区的无线电规定，责任由使用者承担 |
| `dhcp.*` | `auto`，`.100`–`.199`，12 小时 | 内置 DHCP 的启用方式（`auto` / `always` / `off`）、地址池、租期、备用 DNS |
| `nat.*` | `auto`，`VRAirBridgeNat` | NAT 模式（`auto` / `off`）和 WinNAT 名称 |
| `ui.language` | `auto` | `en` / `zh-CN` / `ja` / `ko`；`auto` 跟随 Windows |
| `ui.theme` | `system` | `dark` / `light`；`system` 跟随 Windows |
| `ui.simple` | `true` | `false` = 启动时显示详细视图 |
| `update.autoCheck` | `true` | `false` = 不自动检查更新（“关于”中的“检查更新”仍可用） |

## 命令行

软件是窗口程序。要查看输出和退出码，请在管理员命令提示符中运行 `start /wait VRAirBridgeHotspot.exe <参数>`。

| 参数 | 作用 |
|---|---|
| `--diag [文件]` | 将诊断信息（不含密码）保存到文件后退出，默认保存在数据文件夹 |
| `--driver-status` | 驱动状态；退出码 0 已安装，1 已插入但未安装驱动，2 未插入，3 查询失败 |
| `--install-driver` | 安装内置驱动 |
| `--internet on\|off` | 允许 / 禁止设备上网；软件运行时立即生效 |
| `--lang xx` | 仅本次使用 `en` / `zh-CN` / `ja` / `ko` |
| `--uninstall` | 撤销软件对系统的改动，同“还原 / 卸载” |

## 常见问题

- **头显获得 169.254.x.x 地址**：点击“修复网络”（会处理 Hyper-V 的 Default Switch）。卡巴斯基等第三方防火墙需将热点网络设为受信任。
- **iPhone 显示“无法加入”**：先查看设备列表中的提示。通常在 iPhone 上“忽略此网络”后用“扫码连接”重新加入。仍然连接后立即断开时，关闭该网络的“私有无线局域网地址”，或改用 2.4 GHz。
- **热点开在其他网卡上**：软件按 MAC 地址识别并移回 DWA-F18，不改动电脑上网所用的网卡。
- **未达到满血（2.4 GHz 或 20 MHz）**：“频段”选择 5 GHz，执行“一键优化”，重新插拔网卡后再开启热点。
- **卸载 Meta 软件后驱动丢失**：点击“安装驱动”。
- **指定信道**：在“直连信道”中选择 36–48 或 149–161。Windows 移动热点不支持指定信道。“钉住到网络”已在 1.0.5 移除，它会导致网卡重置。
- **提示“Windows 网络共享故障”**：Windows 自身的故障，重启电脑后恢复。软件自动改用直连模式，热点可正常使用（加密固定为 WPA2，退出软件后热点关闭）。
- **提示“D-Link 网卡反复重启”**：拔下网卡，5 秒后重新插入。重启电脑无效。USB 3 模式开启时出现，说明该接口无法稳定使用 USB 3：更换 USB 3 接口后重新开启该模式。
- **热点开启时 VPN 断网**：热点通过 Windows ICS 共享网络，WireGuard 等全局 VPN（如 Windscribe）可能会断网。开启热点前软件会提示；请断开 VPN 或关闭热点。仅加速游戏流量的加速器（如 UU）不受影响。
- **头显不自动重连**：热点为“仅局域网”时，Android 检测不到互联网，不再自动连接该热点。在头显的 Wi-Fi 列表中重新点选即可。

## 隐私

所有功能在本机运行，无遥测。软件仅访问 GitHub：检查更新（可在“关于”中关闭），以及点击“立即更新”时下载新版本。

`config.json` 以明文保存热点密码。该文件位于用户目录，不在 exe 同目录，exe 可直接分享。诊断信息不含密码，但包含附近的 Wi-Fi 名称。

## 编译

需要 .NET 9 SDK；第二行用 [Inno Setup 6](https://jrsoftware.org/isinfo.php) 生成 `dist/VRAirBridgeHotspot-Setup.exe`。

```
dotnet publish src/VRAirBridge.App/VRAirBridge.App.csproj -c Release -o dist
iscc installer/VRAirBridgeHotspot.iss
```

## 许可

MIT，见 [LICENSE](../LICENSE)。内置的 Realtek/D-Link 驱动（1.27.831.2023，WHQL 签名）原样再分发，版权归 Realtek 所有，不在 MIT 许可范围内。

设计语言沿用 [VRChat DLSS5 Cam](https://github.com/AlanBacker/VRChat-DLSS5-Cam)；图标来自 [Lucide](https://lucide.dev)（ISC）。
