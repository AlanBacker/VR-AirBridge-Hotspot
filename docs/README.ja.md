<p align="center">
  <img src="images/app-256.png" width="96" alt="VR Air Bridge ホットスポットのアイコン">
</p>

# VR Air Bridge ホットスポット

[English](../README.md) · [简体中文](README.zh-CN.md) · **日本語** · [한국어](README.ko.md)

[![Release](https://img.shields.io/github/v/release/AlanBacker/VR-AirBridge-Hotspot?label=download)](https://github.com/AlanBacker/VR-AirBridge-Hotspot/releases/latest)
[![Build](https://github.com/AlanBacker/VR-AirBridge-Hotspot/actions/workflows/build.yml/badge.svg)](https://github.com/AlanBacker/VR-AirBridge-Hotspot/actions/workflows/build.yml)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue)](../LICENSE)

D-Link DWA-F18（Meta の「VR Air Bridge」、Realtek RTL8852AU）を、Quest で PC VR をストリーミングするための独立した 5 GHz / 80 MHz / Wi-Fi 6 / 2×2 ホットスポットにします。
Meta のソフトウェアは不要で、PC 本体の Wi-Fi 接続もそのまま使えます。

<p align="center">
  <img src="images/ja/simple-ja-dark.png" width="900" alt="シンプル表示：デバイス 2 台接続中、接続待ち、設定ページ">
</p>

## 機能

- **シンプル表示**：オン / オフのボタン 1 つと、ホットスポットの名前、パスワード、接続中のデバイスだけを表示します。すべてのパネルと設定は詳細表示にあります。
- **ホットスポットの確認**：実際のビーコンからチャンネル、帯域幅、プロトコル、空間ストリーム数を読み取ります（2 枚目の無線アダプターが必要）。
- **独自の DHCP と NAT**：Windows のインターネット接続の共有（ICS）に頼らずに、アドレス配布とインターネット接続を行います。
- **直接モード**（既定）：アプリが Windows の接続共有を使わず、Wi-Fi サービスから直接ホットスポットを開始します。接続共有の不具合（ホットスポットが開始の 1～2 秒後に止められ、PC の再起動が必要）の影響を受けず、5 GHz のチャンネルも選べます。WPA3 を使う場合や、アプリ終了後もホットスポットをオンのままにする場合は、Windows のモバイル ホットスポットを使えます。
- **インターネットの切り替え**：「デバイスのインターネット利用を許可」をオフにすると LAN のみになり、ストリーミングはそのまま使えます。
- **ドライバー内蔵**：Meta のアンインストーラーが消すドライバーを「ドライバーをインストール」で戻せます。
- **チャンネル パネル**：周辺の 5GHz Wi-Fi を 80MHz ブロックごとに表示します。
- **パフォーマンス**：直接モードでチャンネルを「最も空いているチャンネル」にすると、周辺 Wi-Fi のスキャン結果から最も空いている 5 GHz ブロックを選びます。「ビームフォーミング」は接続中のデバイスに電波を集中させ、「遅延テスト」はヘッドセットに ping を 200 回送信します。
- **試験的な機能**（現地の電波法規に違反する可能性があります。使用は自己責任です）：送信出力の制限解除、チャンネル回避の無効化、直接モードでのレーダー (DFS) チャンネル 100–128。アダプターはレーダーを検出しません。
- **ウォッチドッグとトレイ**：切れたホットスポットを自動で再開し、ウィンドウを閉じてもトレイで動き続けます。
- **USB 3 モード**：アダプターを USB 3 デバイスとして動かし、より高いビットレートを使えます（既定でオン）。USB 3 を維持できないポートでは自動的に USB 2.0 に戻ります。
- **接続の診断**：スマートフォンがつながらない理由（パスワード違い、接続直後の切断、アドレス未取得）をデバイス一覧に表示します。「QR で接続」のコードを読み取れば、パスワードを入力せずに参加できます。
- **自動更新**：1 日 1 回 GitHub で新しいバージョンを確認します。「今すぐ更新」でダウンロードと SHA-256 の検証を行い、数秒で再起動します（ホットスポットは切れません）。
- **ワンクリック ツール**：ワンクリック最適化、ネットワークを修復、元に戻す / アンインストール。
- **4 言語の UI**（English、简体中文、日本語、한국어）、ダーク / ライト テーマ。

## 動作環境

- Windows 10 2004 以降または Windows 11（64 ビット）。
- D-Link DWA-F18 と、PC をインターネットにつなぐもう 1 つのアダプター（Wi-Fi または有線 LAN）。
- 管理者権限。

## クイック スタート

1. [Releases](https://github.com/AlanBacker/VR-AirBridge-Hotspot/releases) から `VRAirBridgeHotspot-Setup.exe` をダウンロードしてインストールします。ポータブル版の `VRAirBridgeHotspot.exe`（1 ファイル）も使えます。SmartScreen が表示されたら「詳細情報」→「実行」をクリックします（どちらも未署名です）。
2. ダブルクリックで起動し、管理者の確認で「はい」をクリックします。
3. DWA-F18 を挿し、ドライバーがないと表示されたら「ドライバーをインストール」をクリックします。
4. 初回起動時にホットスポット名 `AirBridge-XXXX` とランダムなパスワードが設定されます。変更するときは名前の横の編集ボタンをクリックします。
5. 電源ボタンをクリックし、ヘッドセットを接続します（アドレスは `192.168.137.100–199`）。あとはストリーミング アプリ（Virtual Desktop、Steam Link など）でこの PC を選びます。

右上のボタンで、すべてのパネルと設定がある詳細表示に切り替えられます。

削除するときは「設定 → アプリ」からアンインストールします。先にシステムの変更を元に戻します。ポータブル版は「元に戻す / アンインストール」をクリックしてから exe を削除します。

<table>
  <tr>
    <td align="center" width="50%"><img src="images/ja/start-ja-light.png" alt="「はじめに」ページ、ライト テーマ"><br>はじめに</td>
    <td align="center" width="50%"><img src="images/ja/perf-ja-dark.png" alt="詳細表示：チャンネル 44 で動作中、「パフォーマンス」を開いた状態"><br>詳細表示</td>
  </tr>
  <tr>
    <td align="center"><img src="images/ja/channel-ja-dark.png" alt="チャンネル パネル"><br>チャンネル</td>
    <td align="center"><img src="images/ja/traymenu-ja-dark.png" alt="トレイ メニュー"><br>トレイ</td>
  </tr>
  <tr>
    <td align="center"><img src="images/ja/qr-ja-dark.png" alt="「QR で接続」ダイアログ"><br>QR で接続</td>
    <td align="center"><img src="images/ja/update-ja-light.png" alt="更新バナーとバージョン情報"><br>更新</td>
  </tr>
</table>

## 設定

設定は `%LocalAppData%\VRAirBridgeHotspot\config.json` に保存され（ログも同じ場所）、ほとんどはアプリ内で変更できます。v1.0.2 以前が exe の隣に置いていたファイルは、初回起動時にそこへ移動します。手で編集した後は「保存して適用」をクリックするか、アプリを再起動してください。

| キー | 既定値 | 内容 |
|---|---|---|
| `ssid` | `AirBridge-XXXX` | ホットスポット名（XXXX は DWA-F18 の MAC アドレス末尾 4 桁） |
| `password` | ランダム 12 文字 | パスワード、半角英数字・記号 8～63 文字 |
| `band` | `5GHz` | `5GHz` / `2.4GHz` / `Auto` |
| `internet.allow` | `true` | `false` で LAN のみ |
| `usb3` | `true` | `false` = アダプターを常に USB 2.0 デバイスとして動かす |
| `engine` | `auto` | ホットスポット モード：`direct` = 直接モード、`windows` = Windows のモバイル ホットスポット、`auto` = 直接モード（暗号化が WPA3 のとき、「終了後もホットスポットをオンのままにする」がオンのとき、直接モードを開始できないときは Windows のモバイル ホットスポット） |
| `channel.direct` | `0` | 直接モードの 5 GHz チャンネル（`0` = アダプターが選択、`-1` = 最も空いているチャンネル） |
| `tweaks.beamforming` | `false` | `true` = ビームフォーミングを有効にする |
| `tweaks.riskAccepted` | `false` | `true` = 試験的な機能を有効にする。このときだけ `tweaks.noPowerLimit`、`tweaks.noAdaptivity`、`tweaks.dfs`（レーダーチャンネル 100–128）、`tweaks.extra` が適用されます |
| `tweaks.extra` | `{}` | アダプターのドライバーのその他の設定（`"名前": "数値"`）。`tweaks.riskAccepted` が `true` の間だけ適用され、項目を削除すると元の値に戻ります。設定によっては電波に関する法令の範囲を外れることがあり、その責任は利用者が負います |
| `dhcp.*` | `auto`、`.100`～`.199`、12 時間 | 本アプリが DHCP を行う条件（`auto` / `always` / `off`）、アドレス プール、リース期間、代替 DNS |
| `nat.*` | `auto`、`VRAirBridgeNat` | NAT モード（`auto` / `off`）と WinNAT 名 |
| `ui.language` | `auto` | `en` / `zh-CN` / `ja` / `ko`。`auto` は Windows に合わせる |
| `ui.theme` | `system` | `dark` / `light`。`system` は Windows に合わせる |
| `ui.simple` | `true` | `false` = 詳細表示で開く |
| `update.autoCheck` | `true` | `false` = 更新を自動で確認しない（「バージョン情報」の「更新を確認」は使えます） |

## コマンド ライン

ウィンドウ アプリなので、出力と終了コードを見るには管理者のコマンド プロンプトで `start /wait VRAirBridgeHotspot.exe <オプション>` を実行します。

| オプション | 動作 |
|---|---|
| `--diag [ファイル]` | 診断情報（パスワードを除く）をファイル（既定はデータ フォルダー）に保存して終了 |
| `--driver-status` | ドライバーの状態。終了コード 0 インストール済み、1 接続済みだがドライバーなし、2 未接続、3 取得失敗 |
| `--install-driver` | 内蔵ドライバーをインストール |
| `--internet on\|off` | 接続したデバイスのインターネット アクセスを許可 / 禁止。アプリ実行中なら即時反映 |
| `--lang xx` | 今回だけ `en` / `zh-CN` / `ja` / `ko` で表示 |
| `--uninstall` | 本アプリによるシステムの変更を元に戻す（「元に戻す / アンインストール」と同じ） |

## トラブルシューティング

- **ヘッドセットのアドレスが 169.254.x.x**：「ネットワークを修復」をクリックします（Hyper-V の Default Switch にも対応）。Kaspersky などのファイアウォールでは、ホットスポットのネットワークを信頼済みにしてください。
- **iPhone で「接続できません」**：まずデバイス一覧のヒントを確認します。多くの場合、iPhone で「このネットワーク設定を削除」してから「QR で接続」で参加し直せば解決します。それでもすぐ切れる場合は、このネットワークの「プライベート Wi-Fi アドレス」をオフにするか、2.4 GHz を試してください。
- **ホットスポットが別のアダプターで始まった**：アプリが MAC アドレスで検出して DWA-F18 に移します。PC のインターネット接続に使っているアダプターには触れません。
- **フルスペックにならない（2.4 GHz や 20 MHz）**：「周波数帯」を 5 GHz にして「ワンクリック最適化」を実行し、DWA-F18 を挿し直してから開始し直します。
- **Meta のソフトをアンインストールしたらドライバーが消えた**：「ドライバーをインストール」をクリックします。
- **チャンネルを指定したい**：「直接モードのチャンネル」で 36～48 か 149～161 から選べます。Windows のモバイル ホットスポットでは指定できません。「ネットワークに固定」は 1.0.5 で廃止しました（アダプターがリセットされる原因でした）。
- **「Windows の接続共有に障害」と表示される**：Windows 側の不具合で、PC を再起動しないと直りません。アプリが自動的に直接モードに切り替えるので、ホットスポットはそのまま使えます（セキュリティは WPA2 固定、アプリを終了するとホットスポットも終了します）。
- **「D-Link アダプターが再起動を繰り返しています」と表示される**：アダプターを抜き、5 秒待ってから挿し直してください。PC の再起動では直りません。USB 3 モードがオンのときは、そのポートが USB 3 を維持できません。別の USB 3 ポートに挿して、もう一度オンにしてください。
- **ホットスポット中に VPN が切れる**：ホットスポットは Windows ICS でインターネットを共有するため、WireGuard などのフルトンネル VPN（Windscribe など）が切れることがあります。開始前にアプリが警告します。VPN を切断するか、ホットスポットを停止してください。ゲームの通信だけを中継するアクセラレーター（UU など）は影響を受けません。
- **ヘッドセットが自動で再接続しない**：「LAN のみ」のとき、Android はホットスポットにインターネットがないと判断し、自動接続をやめます。ヘッドセットの Wi-Fi 一覧でホットスポットを選び直してください。

## プライバシー

処理はすべて PC 内で完結し、テレメトリーもありません。アプリが通信するのは GitHub だけです（更新の確認と、「今すぐ更新」をクリックしたときのダウンロード）。確認は「バージョン情報」でオフにできます。

`config.json` にはホットスポットのパスワードが平文で保存されます。ユーザー プロファイル内にあるので、exe はそのまま共有できます。診断情報にパスワードは含まれませんが、周辺の Wi-Fi 名は含まれます。

## ビルド

.NET 9 SDK が必要です。2 行目は [Inno Setup 6](https://jrsoftware.org/isinfo.php) で `dist/VRAirBridgeHotspot-Setup.exe` を作ります。

```
dotnet publish src/VRAirBridge.App/VRAirBridge.App.csproj -c Release -o dist
iscc installer/VRAirBridgeHotspot.iss
```

## ライセンス

MIT ライセンスです（[LICENSE](../LICENSE)）。同梱の Realtek/D-Link ドライバー（1.27.831.2023、WHQL 署名済み）は改変せずに再配布しているもので、著作権は Realtek にあり MIT ライセンスの対象外です。

デザイン言語は [VRChat DLSS5 Cam](https://github.com/AlanBacker/VRChat-DLSS5-Cam) を踏襲しています。アイコンは [Lucide](https://lucide.dev)（ISC）です。
