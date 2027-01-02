using System.Net;
using VRAirBridge.App.Ui.ViewModels;
using VRAirBridge.Core;
using VRAirBridge.Core.Beacon;
using VRAirBridge.Core.Clients;
using VRAirBridge.Core.Dhcp;
using VRAirBridge.Core.Hotspot;
using VRAirBridge.Core.Logging;
using VRAirBridge.Core.Nat;
using VRAirBridge.Core.Net;
using VRAirBridge.Core.Settings;
using VRAirBridge.Core.SystemSetup;
using VRAirBridge.Core.Update;

namespace VRAirBridge.App.Ui.Services;

/// <summary>One screenshot state: mock settings + status + log, plus an optional tweak of the view model.</summary>
internal sealed record MockScene(string Name, AppSettings Settings, AppStatus Status, bool IsAdmin, IReadOnlyList<LogEntry> Log,
    Action<MainViewModel>? Setup = null);

/// <summary>
/// Fake data for <c>--ui-screenshot</c>. Never touches config.json: the settings are built here, with a demo SSID and a
/// demo password, so no real credentials can end up in a PNG. Strings come from the current language.
/// </summary>
internal static class MockData
{
    internal const string DemoSsid = "VR-AirBridge-Demo";
    private const string DemoPassword = "demo-pass-2468";
    private const string UplinkSsid = "HomeWiFi-5G";

    internal static readonly string[] SceneNames = { "start", "stopped", "running", "lanonly", "direct", "channel", "error", "update", "qr", "usbport", "vpn", "perf", "perfrisk", "perfconfirm", "unseen" };

    /// <summary>Scenes of the simple view, rendered at its own (small) window size.</summary>
    internal static readonly string[] SimpleSceneNames =
    {
        "simple-off", "simple-starting", "simple-wait", "simple-on", "simple-direct", "simple-error", "simple-nodriver", "simple-notadmin",
        "simple-weak", "simple-update", "simple-settings", "simple-qr",
    };

    internal static MockScene Build(string name)
    {
        ChannelInfo.DfsUsable = name == "perfrisk";   // that scene has the radar channels switched on: the channel panel lists them as usable
        return Scene(name);
    }

    private static MockScene Scene(string name) => name switch
    {
        "start" => Start(),
        "stopped" => Stopped(),
        "running" => Running(lanOnly: false),
        "lanonly" => Running(lanOnly: true),
        "direct" => Direct(),
        "perf" => Perf(risk: false),
        "perfrisk" => Perf(risk: true),
        "perfconfirm" => PerfConfirm(),
        "unseen" => Unseen(),
        "channel" => ChannelPanel(),
        "error" => Error(),
        "update" => Update(),
        "qr" => Qr(),
        "usbport" => UsbPort(),
        "vpn" => Vpn(),
        "simple-off" => Simple(name, Stopped(admin: true)),
        "simple-starting" => Simple(name, Starting()),
        "simple-wait" => Simple(name, Waiting()),
        "simple-on" => Simple(name, Running(lanOnly: false)),
        "simple-direct" => Simple(name, Direct()),
        "simple-error" => Simple(name, Error()),
        "simple-nodriver" => Simple(name, Start()),
        "simple-notadmin" => Simple(name, Stopped()),
        "simple-weak" => Simple(name, UsbPort()),
        "simple-update" => Simple(name, Update()),
        "simple-settings" => Simple(name, Running(lanOnly: false), vm => vm.SimpleSettingsCommand.Execute(null)),
        "simple-qr" => Simple(name, Qr()),
        _ => throw new ArgumentOutOfRangeException(nameof(name), name, null),
    };

    /// <summary>The same state in the simple view.</summary>
    private static MockScene Simple(string name, MockScene scene, Action<MainViewModel>? setup = null)
    {
        scene.Settings.Ui.Simple = true;
        var inner = scene.Setup;
        return scene with { Name = name, Setup = setup == null ? inner : vm => { inner?.Invoke(vm); setup(vm); } };
    }

    /// <summary>"Start hotspot" was just clicked.</summary>
    private static MockScene Starting()
    {
        var s = Settings(setupDone: true);
        var st = new AppStatus
        {
            State = OverallState.Starting,
            Headline = AppStatus.HeadlineFor(OverallState.Starting),
            Detail = Loc.T("watchdog.startingHotspot2"),
            BusyText = Loc.T("watchdog.startingHotspot"),
            DesiredOn = true,
            IsAdmin = true,
            Usb3Wanted = true,   // the default
            Hotspot = Snapshot(HotspotState.Off, 0),
            Dongle = Dongle(),
            Driver = DriverOk(),
            Dhcp = new DhcpStatus(DhcpProvider.None, Loc.T("dhcp.notRunning"), null),
            Nat = new NatStatus(NatProvider.None, Loc.T("status.notRunning"), false),
            Channel = Channel(goChannel: null, uplinkChannel: 36),
            InternetAllowed = true,
        };
        return new MockScene("starting", s, st, true, Log(running: false));
    }

    /// <summary>The hotspot is on and nothing has joined yet.</summary>
    private static MockScene Waiting()
    {
        var s = Settings(setupDone: true);
        s.Internet.Allow = false;
        var st = RunningStatus(s, Array.Empty<ClientRow>(), goChannel: 149, pin: null, lanOnly: true);
        return new MockScene("waiting", s, st, true, Log(running: true));
    }

    /// <summary>
    /// Layout check: the running dashboard with a log long enough to overflow its list (85 lines, a few of them long
    /// enough to wrap in the compact layout). The newest line is <see cref="NewestLongLogLine"/>.
    /// </summary>
    internal static MockScene LongLog() => Running(lanOnly: false) with { Name = "longlog", Log = LongLogEntries() };

    internal static string NewestLongLogLine => Loc.T("internet.appliedOn");

    // ------------------------------------------------------------------ scenes

    private static MockScene Start()
    {
        var s = Settings(setupDone: false);
        var drv = new DriverState(DriverStateKind.PresentNoDriver)
        {
            DeviceName = "802.11ax WLAN Adapter",
            PnpId = @"USB\VID_2001&PID_3323\00E04C000001",
            ErrorCode = 28,
        };
        var st = new AppStatus
        {
            State = OverallState.Stopped,
            Headline = AppStatus.HeadlineFor(OverallState.Stopped),
            Detail = Loc.T("watchdog.clickStartHotspotTurnIt"),
            IsAdmin = true,
            Usb3Wanted = true,   // the default
            Hotspot = Snapshot(HotspotState.Off, 0),
            Driver = drv,
            Hints = new[] { DriverStrings.InlineWarning },
            InternetAllowed = true,
        };
        return new MockScene("start", s, st, true, Log(running: false));
    }

    private static MockScene Stopped(bool admin = false)
    {
        var s = Settings(setupDone: true);
        var st = new AppStatus
        {
            State = OverallState.Stopped,
            Headline = AppStatus.HeadlineFor(OverallState.Stopped),
            Detail = Loc.T("watchdog.clickStartHotspotTurnIt"),
            IsAdmin = admin,
            Usb3Wanted = true,   // the default
            Hints = admin ? Array.Empty<string>() : new[] { Loc.T("watchdog.notRunningAsAdministratorBuilt") }, // what the watchdog reports when not admin
            Hotspot = Snapshot(HotspotState.Off, 0),
            Dongle = Dongle(),
            Driver = DriverOk(),
            Dhcp = new DhcpStatus(DhcpProvider.None, Loc.T("dhcp.notRunning"), null),
            Nat = new NatStatus(NatProvider.None, Loc.T("status.notRunning"), false),
            Channel = Channel(goChannel: null, uplinkChannel: 36),
            InternetAllowed = true,
        };
        return new MockScene("stopped", s, st, admin, Log(running: false, admin: admin));
    }

    /// <summary>"Start hotspot" while a VPN is connected: the warning dialog over the stopped dashboard (demo adapter).</summary>
    private static MockScene Vpn()
    {
        var vpn = new[] { new VpnAdapter("WindscribeWireguard", "WireGuard Tunnel", "WireGuard") };
        return Stopped(admin: true) with { Name = "vpn", Setup = vm => _ = vm.ShowVpnWarningAsync(vpn) };
    }

    private static MockScene Running(bool lanOnly)
    {
        var s = Settings(setupDone: true);
        s.Internet.Allow = !lanOnly;
        var clients = Clients();
        var st = RunningStatus(s, clients, goChannel: 149, pin: null, lanOnly);
        return new MockScene(lanOnly ? "lanonly" : "running", s, st, true, Log(running: true),
            vm => vm.SecNetwork.IsExpanded = true);
    }

    /// <summary>Direct mode chosen in the settings, with a channel of the user's choice (LAN only, as for VR streaming).</summary>
    private static MockScene Direct()
    {
        var s = Settings(setupDone: true);
        s.Internet.Allow = false;
        s.Engine = EnginePolicy.Direct;
        s.Channel.Direct = 149;
        var st = RunningStatus(s, Clients().Take(1).ToList(), goChannel: 149, pin: null, lanOnly: true, direct: true);
        return new MockScene("direct", s, st, true, Log(running: true));
    }

    /// <summary>
    /// The performance card alone: the tweak switched on and a latency result. With <paramref name="risk"/> the
    /// experimental options are open as well, and the hotspot is on a radar channel.
    /// </summary>
    private static MockScene Perf(bool risk)
    {
        var s = Settings(setupDone: true);
        s.Internet.Allow = false;
        s.Engine = EnginePolicy.Direct;
        s.Channel.Direct = risk ? 100 : DirectApFormat.ChannelEmptiest;
        s.Tweaks.Beamforming = true;
        if (risk)
        {
            s.Tweaks.RiskAccepted = true;
            s.Tweaks.Dfs = true;
        }
        var st = RunningStatus(s, Clients().Take(1).ToList(), goChannel: risk ? 100 : 44, pin: null, lanOnly: true, direct: true);
        return new MockScene(risk ? "perfrisk" : "perf", s, st, true, Log(running: true), vm =>
        {
            foreach (var sec in vm.Sections) sec.IsExpanded = sec == vm.SecPerf;
            vm.SetMockLatency(3.2, 0.9, 9.8);
        });
    }

    /// <summary>
    /// The hotspot on a radar channel that the PC's other Wi-Fi adapter does not scan: the channel is the one asked for,
    /// the rest is not known. The latency test ran against an idle device.
    /// </summary>
    private static MockScene Unseen()
    {
        var p = Perf(risk: true);
        p.Settings.Channel.Direct = 124;
        var st = RunningStatus(p.Settings, Clients().Take(1).ToList(), goChannel: 124, pin: null, lanOnly: true, direct: true,
            unseenNote: BeaconChecker.NotSeenReason("Intel(R) Wi-Fi 6E AX211 160MHz", 124));
        return p with
        {
            Name = "unseen",
            Status = st,
            Setup = vm =>
            {
                foreach (var sec in vm.Sections) sec.IsExpanded = sec == vm.SecPerf;
                vm.SetMockLatency(14.3, 19.6, 119.0, 2.5, idle: true);
            },
        };
    }

    /// <summary>Switching "Experimental options" on: the question that comes first.</summary>
    private static MockScene PerfConfirm() => Perf(risk: false) with
    {
        Name = "perfconfirm",
        Setup = vm =>
        {
            foreach (var sec in vm.Sections) sec.IsExpanded = sec == vm.SecPerf;
            vm.ShowMockRiskConfirm();
        },
    };

    /// <summary>The channel card in front: the other cards are folded.</summary>
    private static MockScene ChannelPanel()
    {
        var s = Settings(setupDone: true);
        s.Ui.Advanced = true;
        var st = RunningStatus(s, Clients().Take(1).ToList(), goChannel: 36, pin: null, lanOnly: false);
        return new MockScene("channel", s, st, true, Log(running: true), vm =>
        {
            vm.SecHotspot.IsExpanded = false;
            vm.SecNetwork.IsExpanded = false;
        });
    }

    /// <summary>The D-Link is on a crowded USB hub and hears far less than the built-in Wi-Fi: the hint plus the "plug it in here" picture.</summary>
    private static MockScene UsbPort()
    {
        var s = Settings(setupDone: true);
        var rx = new RxReport(new RxCompare(3, 44, -88, -44), "Intel(R) Wi-Fi 6E AX211 160MHz", true,
            new[] { "USB Keyboard", "USB Microphone", "Portable Drive" });
        var st = RunningStatus(s, Array.Empty<ClientRow>(), goChannel: 149, pin: null, lanOnly: false, rx: rx);
        return new MockScene("usbport", s, st, true, Log(running: true));
    }

    /// <summary>An update is offered, and a phone failed the password check (it never got in, so Windows does not list it).</summary>
    private static MockScene Update()
    {
        var s = Settings(setupDone: true);
        var now = DateTime.UtcNow;
        var joins = new[]
        {
            new ClientJoinRecord("1A-6E-B5-0C-4C-34", now.AddMinutes(-1), now.AddSeconds(-50), JoinStage.Left, null, null, JoinFailure.WrongPassword, 2),
            new ClientJoinRecord("2C-26-17-4A-9B-01", now.AddMinutes(-9), now.AddMinutes(-9), JoinStage.GotIp, "192.168.137.101", "Quest-3", null, 1),
        };
        var st = RunningStatus(s, Clients().Take(1).ToList(), goChannel: 149, pin: null, lanOnly: false, joins);
        return new MockScene("update", s, st, true, Log(running: true), vm =>
        {
            // only "About" open, so the shot shows the banner and the update row in About together
            foreach (var sec in vm.Sections) sec.IsExpanded = sec == vm.SecAbout;
            vm.SetMockUpdate(DemoRelease());
        });
    }

    /// <summary>"Join by QR" dialog over the running dashboard (demo SSID and demo password only).</summary>
    private static MockScene Qr()
    {
        var scene = Running(lanOnly: false);
        return scene with { Name = "qr", Setup = vm => _ = vm.ShowQrAsync() };
    }

    internal static ReleaseInfo DemoRelease() => new(
        "v1.0.9", "1.0.9", "v1.0.9", "", "https://github.com/AlanBacker/VR-AirBridge-Hotspot/releases/tag/v1.0.9",
        DateTime.UtcNow.AddHours(-3), false, false,
        new ReleaseAsset(AppInfo.ExeName, 75_000_000, "https://github.com/AlanBacker/VR-AirBridge-Hotspot/releases/download/v1.0.9/" + AppInfo.ExeName,
            new string('0', 64)));

    private static MockScene Error()
    {
        var s = Settings(setupDone: true);
        var snap = Snapshot(HotspotState.Error, 0) with { Error = Loc.T("watchdog.hotspotUnavailable") };
        var st = new AppStatus
        {
            State = OverallState.Error,
            Headline = AppStatus.HeadlineFor(OverallState.Error),
            Detail = Loc.T("watchdog.hotspotUnavailable"),
            DesiredOn = true,
            IsAdmin = true,
            Usb3Wanted = true,   // the default
            Hotspot = snap,
            Dongle = Dongle(),
            Driver = DriverOk(),
            Dhcp = new DhcpStatus(DhcpProvider.None, Loc.T("dhcp.notRunning"), null),
            Nat = new NatStatus(NatProvider.None, Loc.T("status.notRunning"), false),
            Channel = Channel(goChannel: null, uplinkChannel: 36),
            InternetAllowed = true,
        };
        return new MockScene("error", s, st, true, Log(running: false, error: true), vm =>
            vm.Toasts.Show(Loc.T("ui.opFailed", Loc.T("watchdog.hotspotUnavailable")), Tone.Bad, persistent: true));
    }

    // ------------------------------------------------------------------ pieces

    private static AppSettings Settings(bool setupDone)
    {
        var s = new AppSettings
        {
            Ssid = DemoSsid,
            Password = DemoPassword,
            Band = "5GHz",
            Auth = "WPA2",
            AutoStart = true,
            StartHotspotOnLaunch = true,
            MinimizeToTray = true,
            KeepHotspotOnClose = true,
            ShowDebugLog = false,
        };
        s.Ui.SetupDone = setupDone;
        s.Ui.Simple = false; // the detailed view, unless a scene asks for the simple one (see Simple)
        s.Ui.Language = Loc.Current;
        return s;
    }

    private static AppStatus RunningStatus(AppSettings s, IReadOnlyList<ClientRow> clients, int goChannel, PinStatus? pin, bool lanOnly,
        IReadOnlyList<ClientJoinRecord>? joins = null, RxReport? rx = null, bool direct = false, string? unseenNote = null)
    {
        int online = clients.Count(c => c.Online);
        var snap = Snapshot(HotspotState.On, online);
        var dhcpDetail = Loc.T("dhcp.listeningReceivedPacketsSentReplies", "192.168.137.1:67", 18, 18);
        return new AppStatus
        {
            State = OverallState.Running,
            Headline = AppStatus.HeadlineFor(OverallState.Running),
            Detail = Loc.T("watchdog.nameDevicesConnected", DemoSsid, snap.BandText, online, InternetStrings.StatusText(!lanOnly)) + (direct ? Loc.T("direct.suffix") : ""),
            Direct = direct,
            Engine = EnginePolicy.Normalize(s.Engine),
            DesiredOn = true,
            IsAdmin = true,
            Usb3Wanted = true,   // the default
            Hotspot = snap,
            Dongle = Dongle(),
            Go = new GoAdapterInfo("Local Area Connection* 12", "Microsoft Wi-Fi Direct Virtual Adapter #2",
                "{6A3F0C1E-0000-4000-8000-000000000012}", "02-E0-4C-68-00-01", 23,
                IPAddress.Parse("192.168.137.1"), IPAddress.Parse("255.255.255.0")),
            GoOnDongle = true,
            // unseenNote: no scan shows the hotspot, only the channel asked for is known
            Beacon = unseenNote != null ? null : new BeaconResult(DemoSsid, "02:e0:4c:68:00:01", new BeaconInfo(goChannel, 5000 + goChannel * 5, 80, "802.11ax", 2),
                -37, Array.Empty<string>(), "Intel(R) Wi-Fi 6E AX211 160MHz", DateTime.Now.AddMinutes(-3)),
            BeaconNote = unseenNote,
            Dhcp = lanOnly
                ? new DhcpStatus(DhcpProvider.Ours, Loc.T("dhcp.providedByApp", InternetStrings.DhcpLanOnlyNote), dhcpDetail)
                : new DhcpStatus(DhcpProvider.Ours, Loc.T("dhcp.providedByApp2"), dhcpDetail),
            Nat = lanOnly
                ? new NatStatus(NatProvider.LanOnly, InternetStrings.NatLanOnly, true)
                : new NatStatus(NatProvider.Ours, Loc.T("nat.winnat", "VRAirBridgeNat", "192.168.137.0/24"), true),
            UplinkName = Loc.T("common.nameParen", "Ethernet", "Realtek PCIe 2.5GbE Family Controller"),
            Clients = clients,
            Joins = joins ?? Array.Empty<ClientJoinRecord>(),
            Driver = DriverOk(),
            Channel = unseenNote != null ? Channel(goChannel, uplinkChannel: 36) with { GoWidthMHz = null } : Channel(goChannel, uplinkChannel: 36),
            Pin = pin ?? new PinStatus(PinPhase.Off, null, null, ChannelStrings.PinOff),
            InternetAllowed = !lanOnly,
            Usb = new UsbLink(3, true, true, true),
            Hints = rx != null ? new[] { rx.Hint } : Array.Empty<string>(),
            RxWeak = rx?.Compare.Weak == true,
        };
    }

    private static HotspotSnapshot Snapshot(HotspotState state, int clients) => new(
        state, DemoSsid, "5 GHz", "WPA2-Personal", "Ethernet", "{6A3F0C1E-0000-4000-8000-0000000000E1}",
        clients, 8, Array.Empty<TetheringClientInfo>(), null, null);

    private static DongleInfo Dongle() => new(
        "WLAN 2", "D-Link DWA-F18 AX3000 USB Adapter", "00-E0-4C-68-00-01", 21, "{6A3F0C1E-0000-4000-8000-000000000021}",
        @"USB\VID_2001&PID_3323\00E04C680001", DriverStrings.BundledVersion, DriverStrings.BundledDate, "D-Link", 1, 0)
    {
        WirelessMode = "802.11a/n/ac/ax",
    };

    private static DriverState DriverOk() => new(DriverStateKind.DriverOk)
    {
        Version = DriverStrings.BundledVersion,
        Date = DriverStrings.BundledDate,
        Provider = "D-Link",
        AdapterName = "WLAN 2",
        DeviceName = "D-Link DWA-F18 AX3000 USB Adapter",
    };

    private static IReadOnlyList<ClientRow> Clients()
    {
        var now = DateTime.Now;
        return new[]
        {
            new ClientRow("2C-26-17-4A-9B-01", "192.168.137.101", "Quest-3", now.AddSeconds(-2), true, "Meta"),
            new ClientRow("5C-E9-1E-12-34-56", "192.168.137.102", "Pixel-8", now.AddSeconds(-14), true, "Google"),
        };
    }

    private static ChannelReport Channel(int? goChannel, int uplinkChannel)
    {
        var neighbors = new List<NeighborBss>
        {
            new(UplinkSsid, "a4:2b:b0:10:20:30", uplinkChannel, 5000 + uplinkChannel * 5, 80, -48, "802.11ax"),
            new("Neighbor-5G", "70:4f:57:aa:bb:cc", 44, 5220, 80, -71, "802.11ac"),
            new("Office-Guest", "10:13:31:de:ad:01", 100, 5500, 80, -80, "802.11ax"),
            new("Printer-Direct", "8a:ee:01:22:33:44", 157, 5785, 20, -84, "802.11n"),
        };
        var candidates = new List<PinCandidate>
        {
            new(UplinkSsid, uplinkChannel, true, true),
            new("Office-Guest", 100, false, true),
            new("HomeWiFi-2G", 6, false, true),
        };
        return new ChannelReport(DateTime.Now.AddMinutes(-2), "Intel(R) Wi-Fi 6E AX211 160MHz", goChannel, goChannel != null ? 80 : null,
            neighbors, ChannelInfo.Occupancy(neighbors), UplinkSsid, uplinkChannel, candidates, null);
    }

    private static IReadOnlyList<LogEntry> LongLogEntries()
    {
        var t = DateTime.Today.AddHours(20).AddMinutes(14);
        var list = new List<LogEntry>(Log(running: false));
        string pool = Loc.T("dhcp.dhcpSettingsUpdatedPool", "192.168.137.100", "192.168.137.199", "DNS 192.168.137.1, 223.5.5.5, 8.8.8.8");
        string beacon = Loc.T("watchdog.beaconCheck", "Intel(R) Wi-Fi 6E AX211 160MHz",
            "149 (5745 MHz) / 80 MHz / 802.11ax / 2 x 2 / RSSI -37 dBm / " + Loc.T("dhcp.listeningReceivedPacketsSentReplies", "192.168.137.1:67", 18, 18));
        for (int i = 0; i < 12; i++)
        {
            var at = t.AddSeconds(10 + i * 30);
            list.Add(new(at, LogLevel.Info, Loc.T("watchdog.userClickedStartHotspot")));
            list.Add(new(at.AddSeconds(1), LogLevel.Ok, Loc.T("watchdog.hotspotStarted")));
            list.Add(new(at.AddSeconds(2), LogLevel.Info, pool));
            list.Add(new(at.AddSeconds(3), i % 3 == 0 ? LogLevel.Warn : LogLevel.Info, Loc.T("watchdog.otherWiFiNetworksSame", 1, UplinkSsid)));
            list.Add(new(at.AddSeconds(4), LogLevel.Ok, beacon));
            list.Add(new(at.AddSeconds(5), LogLevel.Info, Loc.T("nat.icsIsnTWorkingCreating", "VRAirBridgeNat", "192.168.137.0/24")));
            list.Add(new(at.AddSeconds(6), LogLevel.Info, Loc.T("watchdog.deviceConnected", "Quest-3", "192.168.137.101")));
        }
        list.Add(new(t.AddMinutes(7), LogLevel.Ok, NewestLongLogLine));
        return list;
    }

    private static IReadOnlyList<LogEntry> Log(bool running, bool error = false, bool admin = true)
    {
        var t = DateTime.Today.AddHours(20).AddMinutes(14);
        var list = new List<LogEntry>
        {
            new(t, LogLevel.Info, Loc.T("ui.logline.started", Loc.T("app.name"), AppInfo.Version, Loc.T(admin ? "common.yes" : "common.no"), @"C:\Tools\VRAirBridgeHotspot")),
        };
        if (running)
        {
            list.Add(new(t.AddSeconds(3), LogLevel.Ok, Loc.T("watchdog.hotspotStarted")));
            list.Add(new(t.AddSeconds(41), LogLevel.Info, Loc.T("watchdog.deviceConnected", "Quest-3", "192.168.137.101")));
            list.Add(new(t.AddSeconds(95), LogLevel.Info, Loc.T("watchdog.deviceConnected", "Pixel-8", "192.168.137.102")));
        }
        if (error)
        {
            list.Add(new(t.AddSeconds(5), LogLevel.Warn, Loc.T("watchdog.hotspotUnavailable")));
            list.Add(new(t.AddSeconds(6), LogLevel.Error, Loc.T("ui.opFailed", Loc.T("watchdog.hotspotUnavailable"))));
        }
        return list;
    }
}
