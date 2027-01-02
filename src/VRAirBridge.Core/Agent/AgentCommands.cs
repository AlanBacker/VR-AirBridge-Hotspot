using System.Net.NetworkInformation;
using System.Net.Sockets;
using VRAirBridge.Core.Hotspot;
using VRAirBridge.Core.Logging;
using VRAirBridge.Core.Net;
using VRAirBridge.Core.SystemSetup;
using VRAirBridge.Core.Util;

namespace VRAirBridge.Core.Agent;

/// <summary>
/// The commands of the headless mode. Everything a command returns is an explicit list of fields: the hotspot password and
/// Wi-Fi keys are never part of an answer. The commands marked "dev" exist only in development builds; they run single steps
/// (enable an adapter, move Wi-Fi Direct, restart ICS) so that timing problems can be studied on real hardware.
/// No command can switch off anything but a wireless adapter, so the PC's wired connection is never touched.
/// </summary>
public sealed class AgentCommands
{
    private readonly Watchdog _wd;
    private readonly LogRing _log;
    private readonly bool _dev;
    private readonly Action<bool> _quit;
    private readonly Func<string?, string?>? _reload;
    private readonly string _version;

    /// <param name="quit">Ends the agent; true = stop the hotspot too.</param>
    /// <param name="reload">Dev: restarts the agent from the given exe (null = the same file). Returns an error text or null.</param>
    public AgentCommands(Watchdog wd, LogRing log, string version, bool dev, Action<bool> quit, Func<string?, string?>? reload = null)
    {
        _wd = wd;
        _log = log;
        _version = version;
        _dev = dev;
        _quit = quit;
        _reload = reload;
    }

    public static readonly IReadOnlyList<string> Help = new[]
    {
        "ping | help",
        "status                      what the main window shows, plus retry state",
        "log [n] | log since <seq>   recent log lines",
        "start [force] | stop        like the buttons (start refuses while a VPN is active, unless forced)",
        "wait <running|stopped|settled> [seconds]",
        "pin <ssid>|off              the experimental channel pin setting",
        "usb3 [on|off]               the USB 3 mode setting (a running hotspot is stopped first and started again afterwards)",
        "internet [on|off]           devices on the hotspot may reach the internet (like the switch in the window)",
        "tweaks [name on|off ...]    driver tweaks: beamforming risk noPowerLimit noAdaptivity dfs; tweaks extra <name> <number|->",
        "radar                       radar channels: who answers on the driver's control device, and the region note (read-only)",
        "latency [ip] [count]        latency test (echo requests) to a device on the hotspot",
        "engine [auto|windows|direct] [channel]   what starts the hotspot; channel = the direct access point's (0 = the driver's choice)",
        "repair                      'Repair network' (the Hyper-V Default Switch is left alone)",
        "probe                       adapters, Wi-Fi Direct, services, ICS, VPN",
        "quit [stop]                 end the agent (stop = also stop the hotspot)",
    };

    private static readonly (string Name, string Guid, string Keywords)[] TraceProviders =
    {
        ("SharedAccess_NAT", "{A6F32731-9A38-4159-A220-3D9B7FC5FE5D}", "0xffffffffffffffff"),
        ("SharedAccess (TraceLogging)", "{8F3C64A5-69C2-4CDA-93CB-B1031E362B8F}", "0xffffffffffffffff"),
        ("MobileHotspot triage (TraceLogging)", "{6E7D386C-24D2-4489-8251-E612D16698CF}", "0xffffffffffffffff"),
        ("Tethering-Manager", "{CC311F1F-623C-4CA4-BA44-A458016555E8}", "0xffffffffffffffff"),
        ("Tethering-Station", "{585CAB4F-9351-436E-9D99-DC4B41A20DE0}", "0xffffffffffffffff"),
        ("WiFiHotspotService", "{814182FE-58F7-11E1-853C-78E7D1CA7337}", "0xffffffffffffffff"),
        ("IPNAT", "{A67075C2-3E39-4109-B6CD-6D750058A732}", "0xffffffffffffffff"),
        ("Host-Network-Service", "{0C885E0D-6EB6-476C-A048-2457EED3A5C1}", "0xffffffffffffffff"),
        ("Service Control Manager", "{555908D1-A6D7-4695-8E1E-26931D2012F4}", "0xffffffffffffffff"),
        ("Services", "{0063715B-EEDA-4007-9429-AD526F62696E}", "0xffffffffffffffff"),
        ("Kernel-Process (start/stop only)", "{22FB2CD6-0E7B-422B-A0C7-2FAD1FD0E716}", "0x10"),
        ("WLAN-AutoConfig", "{9580D7DD-0379-4658-9870-D5BE7D52D6DE}", "0xffffffffffffffff"),
    };

    public static readonly IReadOnlyList<string> DevHelp = new[]
    {
        "set [name [value]]          timings of StartPolicy",
        "adapter <enable|disable> <dongle|name> [auto|wmi|pnp|powershell]   wireless adapters only",
        "wfd move                    move Wi-Fi Direct to the D-Link",
        "ics restart                 restart the ICS service",
        "tether <start|stop>         the bare hotspot call, without the watchdog's checks",
        "usbmode [driver|usb2|usb3]  the D-Link driver's USB mode setting (applies when the adapter next starts)",
        "drv <get|set|del> <name> [value]   one value of the D-Link's driver key",
        "svc <start|stop|status> <RTUsbSwSrvc|SharedAccess>",
        "usbctl [restart|cycle]      the USB controller the D-Link hangs on (refused when anything else is connected to it)",
        "flap [hold [usb3]]          restarts of the D-Link counted lately; hold = treat it as restarting by itself now (usb3 = as a USB 3 loop)",
        "direct demo <on|off>        the direct access point uses a fixed test name and passphrase instead of the settings (not saved)",
        "direct fail <on|off>        every start of the direct access point fails (to see \"auto\" fall back to Windows' hotspot)",
        "trace <start|stop>          Windows' own event tracing for hotspot / connection sharing, into debug-trace.etl in the log folder",
        "reload [exe]                restart the agent from a new build",
    };

    public async Task<string> HandleAsync(string line, CancellationToken ct)
    {
        var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0) return AgentJson.Error("empty command; try: help");
        var cmd = parts[0].ToLowerInvariant();
        string Arg(int i) => i < parts.Length ? parts[i] : "";
        string Rest(int i) => i < parts.Length ? string.Join(' ', parts.Skip(i)) : "";

        switch (cmd)
        {
            case "ping":
                return AgentJson.Ok(new { version = _version, pid = Environment.ProcessId, admin = _wd.IsAdmin, dev = _dev, logSeq = _log.LastSeq });
            case "help":
                return AgentJson.Ok(_dev ? Help.Concat(DevHelp).ToList() : Help.ToList());
            case "status":
                return AgentJson.Ok(StatusObject());
            case "log":
            {
                long after = 0;
                int max = 60;
                if (Arg(1).Equals("since", StringComparison.OrdinalIgnoreCase)) { long.TryParse(Arg(2), out after); max = 500; }
                else if (int.TryParse(Arg(1), out var n)) max = Math.Clamp(n, 1, 3000);
                var items = _log.Since(after, max);
                return AgentJson.Ok(new { lastSeq = _log.LastSeq, lines = items.Select(i => $"{i.Seq} {i.Entry.Time:HH:mm:ss.fff} [{i.Entry.Level}] {i.Entry.Message}").ToList() });
            }
            case "start":
            {
                var vpn = VpnDetector.Detect();
                if (vpn.Count > 0 && !Arg(1).Equals("force", StringComparison.OrdinalIgnoreCase))
                    return AgentJson.Error("a VPN is active (" + VpnDetector.Names(vpn) + "): starting the hotspot can cut its connection. Use: start force");
                await _wd.StartHotspotAsync(vpn.Select(v => v.Name));
                return AgentJson.Ok(new { desiredOn = true });
            }
            case "stop":
                await _wd.StopHotspotAsync();
                return AgentJson.Ok(StatusObject());
            case "wait":
                return await WaitAsync(Arg(1).ToLowerInvariant(), double.TryParse(Arg(2), out var secs) ? Math.Clamp(secs, 1, 300) : 60, ct);
            case "pin":
            {
                if (parts.Length < 2) return AgentJson.Ok(new { pin = _wd.Settings.Channel.PinSsid, status = _wd.Pin.Status.Text });
                var ssid = Rest(1);
                var msg = await _wd.SetPinSsidAsync(ssid.Equals("off", StringComparison.OrdinalIgnoreCase) ? "" : ssid);
                return AgentJson.Ok(new { message = msg, pin = _wd.Settings.Channel.PinSsid });
            }
            case "usb3":
            {
                if (parts.Length >= 2)
                {
                    var a = Arg(1).ToLowerInvariant();
                    if (a is not ("on" or "off")) return AgentJson.Error("usb3 [on|off]");
                    var (ok, msg) = await _wd.SetUsb3Async(a == "on");
                    return AgentJson.Ok(new { ok, message = msg, usb3 = _wd.Settings.Usb3, link = _wd.Status.Usb?.Text });
                }
                return AgentJson.Ok(new { usb3 = _wd.Settings.Usb3, link = _wd.Status.Usb?.Text });
            }
            case "internet":
            {
                var a = Arg(1).ToLowerInvariant();
                if (a.Length == 0) return AgentJson.Ok(new { allow = _wd.Settings.Internet.Allow });
                if (a is not ("on" or "off")) return AgentJson.Error("internet [on|off]");
                var (ok, msg) = await _wd.SetInternetAllowedAsync(a == "on");
                return AgentJson.Ok(new { ok, message = msg, allow = _wd.Settings.Internet.Allow });
            }
            case "engine":
            {
                if (parts.Length >= 2)
                {
                    var e = Arg(1).ToLowerInvariant();
                    if (e is not (EnginePolicy.Auto or EnginePolicy.Windows or EnginePolicy.Direct)) return AgentJson.Error("engine [auto|windows|direct] [channel]");
                    int? ch = null;
                    if (parts.Length >= 3)
                    {
                        if (!int.TryParse(Arg(2), out var c) || c < -1) return AgentJson.Error("channel: a number, 0 = the driver's choice, -1 = the emptiest");
                        ch = c;
                    }
                    var err = await _wd.SetEngineAsync(e, ch);
                    if (err != null) return AgentJson.Error(err);
                }
                var es = _wd.Status;
                return AgentJson.Ok(new { engine = _wd.Settings.Engine, channel = _wd.Settings.Channel.Direct, direct = es.Direct, fallback = es.DirectFallback, available = DirectAp.Available });
            }
            case "radar":
            {
                // the driver's control device (DriverControl): asks the driver who it is. Nothing is changed.
                var d = DongleInfo.Find();
                if (d == null) return AgentJson.Error("no D-Link");
                var (info, error) = DriverControl.Query(d.Guid);
                return AgentJson.Ok(new
                {
                    adapter = d.Guid,
                    driver = d.DriverVersion,
                    supported = DriverControl.Supported(d.DriverVersion),
                    answer = info?.Adapter.ToString("B"),
                    build = info == null ? null : "0x" + info.Build.ToString("X"),
                    error,
                    radarRegionFor = _wd.Settings.Revert.RadarRegionFor,
                    radarRegionAtUtc = _wd.Settings.Revert.RadarRegionAtUtc,
                });
            }
            case "tweaks":
            {
                // tweaks                      : what is set, and what the driver key holds
                // tweaks <name> <on|off> ...  : switch (names: beamforming risk noPowerLimit noAdaptivity dfs)
                // tweaks extra <name> <n|->   : a driver setting by name ("-" removes it)
                var t = _wd.Settings.Tweaks.Copy();
                string? message = null;
                if (parts.Length >= 2)
                {
                    if (Arg(1).Equals("extra", StringComparison.OrdinalIgnoreCase))
                    {
                        if (parts.Length < 4) return AgentJson.Error("tweaks extra <name> <number|->");
                        if (Arg(3) == "-") t.Extra.Remove(Arg(2));
                        else if (!DriverTweaks.ValidExtra(Arg(2), Arg(3))) return AgentJson.Error("not a setting name and a whole number");
                        else t.Extra[Arg(2)] = Arg(3);
                    }
                    else
                    {
                        if (parts.Length % 2 == 0) return AgentJson.Error("tweaks <name> <on|off> ...");
                        for (int i = 1; i + 1 < parts.Length; i += 2)
                        {
                            var v = Arg(i + 1).ToLowerInvariant();
                            if (v is not ("on" or "off")) return AgentJson.Error("tweaks <name> <on|off> ...");
                            bool on = v == "on";
                            switch (Arg(i).ToLowerInvariant())
                            {
                                case "beamforming": t.Beamforming = on; break;
                                case "risk": t.RiskAccepted = on; break;
                                case "nopowerlimit": t.NoPowerLimit = on; break;
                                case "noadaptivity": t.NoAdaptivity = on; break;
                                case "dfs": t.Dfs = on; break;
                                default: return AgentJson.Error("unknown tweak: " + Arg(i));
                            }
                        }
                    }
                    var (ok, msg) = await _wd.SetTweaksAsync(t);
                    message = msg;
                    if (!ok) return AgentJson.Error(msg);
                }
                var now = _wd.Settings.Tweaks;
                var guid = DongleInfo.Find()?.Guid;
                var originals = DriverTweaks.ReadOriginals(guid);
                return AgentJson.Ok(new
                {
                    message,
                    set = DriverTweaks.Describe(now),
                    riskAccepted = now.RiskAccepted,
                    driver = DriverTweaks.Wanted(now).Keys.Concat(originals.Keys).Distinct(StringComparer.OrdinalIgnoreCase)
                        .OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToDictionary(n => n, n => UsbModeControl.ReadValue(guid, n) ?? "(default)"),
                    originals,
                });
            }
            case "latency":
            {
                // latency [ip] [count] : echo requests to a device on the hotspot (the first one online when none is named)
                string? ip = parts.Length >= 2 && Arg(1).Contains('.') ? Arg(1) : null;
                int count = int.TryParse(Arg(ip == null ? 1 : 2), out var n) ? Math.Clamp(n, 10, 2000) : 200;
                var r = await _wd.TestLatencyAsync(ip, count, ct: ct);
                if (r == null) return AgentJson.Error("no device to test");
                var x = r.Value.Result;
                return AgentJson.Ok(new { target = r.Value.Target, sent = x.Sent, lost = x.Lost, avg = Math.Round(x.Average, 2), jitter = Math.Round(x.Jitter, 2), p99 = Math.Round(x.P99, 2), max = Math.Round(x.Max, 2), idle = r.Value.Idle });
            }
            case "repair":
                return AgentJson.Ok(await _wd.RepairNetworkAsync(_ => false));
            case "probe":
                return AgentJson.Ok(Probe());
            case "quit":
                _quit(Arg(1).Equals("stop", StringComparison.OrdinalIgnoreCase));
                return AgentJson.Ok(new { quitting = true });
        }
        if (!_dev) return AgentJson.Error("unknown command: " + cmd + "; try: help");

        switch (cmd)
        {
            case "direct" when Arg(1).Equals("fail", StringComparison.OrdinalIgnoreCase):
            {
                bool on = Arg(2).Equals("on", StringComparison.OrdinalIgnoreCase);
                if (!on && !Arg(2).Equals("off", StringComparison.OrdinalIgnoreCase)) return AgentJson.Error("direct fail <on|off>");
                _wd.SetDirectFails(on);
                return AgentJson.Ok(new { fail = on });
            }
            case "direct" when Arg(1).Equals("demo", StringComparison.OrdinalIgnoreCase):
            {
                bool on = Arg(2).Equals("on", StringComparison.OrdinalIgnoreCase);
                if (!on && !Arg(2).Equals("off", StringComparison.OrdinalIgnoreCase)) return AgentJson.Error("direct demo <on|off>");
                _wd.SetDirectOverride(on ? ("ABProbe-app", "abprobe-demo-0000") : null);
                return AgentJson.Ok(new { demo = on });
            }
            case "set":
            {
                if (parts.Length >= 3)
                {
                    if (!double.TryParse(Arg(2), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v))
                        return AgentJson.Error("not a number: " + Arg(2));
                    if (StartPolicy.Tunable(Arg(1), v) == null) return AgentJson.Error("unknown timing: " + Arg(1));
                }
                return AgentJson.Ok(StartPolicy.TunableNames.ToDictionary(n => n, n => StartPolicy.Tunable(n)));
            }
            case "adapter":
            {
                bool enable;
                switch (Arg(1).ToLowerInvariant())
                {
                    case "enable": enable = true; break;
                    case "disable": enable = false; break;
                    default: return AgentJson.Error("adapter <enable|disable> <dongle|name> [auto|wmi|pnp|powershell]");
                }
                var tail = parts.Skip(2).ToList();
                var method = AdapterControl.Auto;
                if (tail.Count >= 2 && (tail[^1].ToLowerInvariant() is "auto" or "wmi" or "pnp" or "powershell"))
                {
                    method = tail[^1].ToLowerInvariant();
                    tail.RemoveAt(tail.Count - 1);
                }
                var name = string.Join(' ', tail);
                var target = FindWireless(name, out var why);
                if (target == null) return AgentJson.Error(why);
                if (!enable && target.Value.Connected)
                    return AgentJson.Error("refused: " + target.Value.Ref.Name + " is connected to a network; disabling it could take the PC offline");
                var r = await _wd.RunExclusiveAsync("debug: adapter " + Arg(1), () => AdapterControl.SetEnabledAsync(target.Value.Ref, enable, null, method));
                _wd.NoteDisturbance(wfdMoved: true);
                return AgentJson.Ok(new { r.Ok, r.Method, steps = r.Steps, adapter = target.Value.Ref.Name });
            }
            case "wfd" when Arg(1).Equals("move", StringComparison.OrdinalIgnoreCase):
            {
                var dongle = DongleInfo.Find();
                if (dongle == null) return AgentJson.Error("the D-Link is not present");
                var pause = WfdRole.AdaptersToPause(WfdRole.OtherAdapters(dongle.Mac), a => WfdRole.WfdPorts(a.PnpId));
                var online = pause.Where(a => a.IsConnected).Select(a => a.Name).ToList();
                if (online.Count > 0 && !Arg(2).Equals("force", StringComparison.OrdinalIgnoreCase))
                    return AgentJson.Error("refused: this would switch off " + string.Join(", ", online) + ", which is connected to a network. Use: wfd move force");
                var r = await _wd.RunExclusiveAsync("debug: wfd move", () => WfdRole.MoveToDongleAsync(dongle, _ => { }, ct));
                _wd.NoteDisturbance(wfdMoved: true);
                return AgentJson.Ok(new { r.Ok, r.Seconds, r.Paused, r.DongleEnabled, dongleHasWfd = WfdRole.DongleHasWfd(dongle) });
            }
            case "ics" when Arg(1).Equals("restart", StringComparison.OrdinalIgnoreCase):
            {
                var r = await _wd.RunExclusiveAsync("debug: ics restart", async () =>
                {
                    bool stopped = await ServiceUtil.StopReliablyAsync(IcsHealth.Service);
                    await Task.Delay(1500, ct);
                    bool started = await ServiceUtil.StartAsync(IcsHealth.Service);
                    return new { stopped, started };
                });
                _wd.NoteDisturbance(icsRestarted: true);
                return AgentJson.Ok(new { r.stopped, r.started, ics = IcsObject() });
            }
            case "tether":
            {
                var sub = Arg(1).ToLowerInvariant();
                if (sub != "start" && sub != "stop") return AgentJson.Error("tether <start|stop>");
                var text = await _wd.RunExclusiveAsync("debug: tether " + sub, async () =>
                {
                    try
                    {
                        if (sub == "start") await _wd.Controller.StartAsync(_wd.Settings, ct);
                        else await _wd.Controller.StopAsync(ct);
                        return "ok";
                    }
                    catch (Exception ex) { return ex.GetType().Name + ": " + ex.Message; }
                });
                return AgentJson.Ok(new { result = text, state = _wd.Controller.StateQuiet().ToString() });
            }
            case "drv":
            {
                var dongle = Dongle();
                if (dongle == null) return AgentJson.Error("the D-Link has not been seen yet");
                var sub = Arg(1).ToLowerInvariant();
                var name = Arg(2);
                if (name.Length == 0 || !name.All(c => char.IsAsciiLetterOrDigit(c) || c is '*' or '_') || !(sub is "get" or "set" or "del") || (sub == "set" && parts.Length < 4))
                    return AgentJson.Error("drv <get|set|del> <name> [value]");
                string? err = sub == "get" ? null : UsbModeControl.WriteValue(dongle.Guid, name, sub == "set" ? Arg(3) : null);
                if (err != null) return AgentJson.Error(err);
                return AgentJson.Ok(new { name, value = UsbModeControl.ReadValue(dongle.Guid, name) });
            }
            case "svc":
            {
                var sub = Arg(1).ToLowerInvariant();
                var name = DebugServices.FirstOrDefault(n => n.Equals(Arg(2), StringComparison.OrdinalIgnoreCase));
                if (name == null || !(sub is "start" or "stop" or "status")) return AgentJson.Error("svc <start|stop|status> <" + string.Join('|', DebugServices) + ">");
                bool? ok = sub switch { "start" => await ServiceUtil.StartAsync(name), "stop" => await ServiceUtil.StopReliablyAsync(name), _ => null };
                var s = ServiceUtil.Get(name);
                return AgentJson.Ok(new { name, ok, state = s?.State, pid = s?.ProcessId });
            }
#if DEV_AGENT
            case "ps":
            {
                // development builds only (compiled out of every other build): a PowerShell script, base64 of UTF-8, run with the agent's rights
                string script;
                try { script = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(Arg(1))); }
                catch { return AgentJson.Error("ps <base64 of a UTF-8 script>"); }
                var r = await Task.Run(() => ProcessRunner.PowerShell(script, 120000));
                return AgentJson.Ok(new { exit = r.ExitCode, timedOut = r.TimedOut, output = r.Combined });
            }
#endif
            case "trace":
            {
                // an ETW session with a fixed list of Windows providers; the file is read afterwards with Get-WinEvent -Path
                const string session = "VRAirBridgeDebug";
                var sub = Arg(1).ToLowerInvariant();
                if (!(sub is "start" or "stop")) return AgentJson.Error("trace <start|stop>");
                var logman = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "logman.exe");
                var file = Path.Combine(Logger.LogDirectory ?? Path.GetTempPath(), "debug-trace.etl");
                string Run(string args)
                {
                    var r = ProcessRunner.Run(logman, args, 30000, ProcessRunner.OemEncoding());
                    return r.TimedOut ? "timed out" : "exit " + r.ExitCode;
                }
                var steps = new List<string>();
                if (sub == "stop")
                {
                    steps.Add(Run("stop " + session + " -ets"));
                    return AgentJson.Ok(new { file, steps, size = File.Exists(file) ? new FileInfo(file).Length : 0 });
                }
                Run("stop " + session + " -ets");
                try { File.Delete(file); } catch { }
                bool first = true;
                foreach (var (name, guid, keywords) in TraceProviders)
                {
                    steps.Add(name + ": " + Run((first ? "start " : "update ") + session + " -ets " + (first ? "-o \"" + file + "\" -ow " : "") + "-p " + guid + " " + keywords + " 0xff"));
                    first = false;
                }
                // extra providers given on the command line: {GUID} ...
                for (int i = 2; Arg(i).Length > 0; i++)
                    if (Guid.TryParse(Arg(i), out var extra))
                        steps.Add(extra.ToString("B") + ": " + Run("update " + session + " -ets -p " + extra.ToString("B") + " 0xffffffffffffffff 0xff"));
                return AgentJson.Ok(new { file, steps });
            }
            case "flap":
            {
                if (Arg(1).Equals("hold", StringComparison.OrdinalIgnoreCase) && !await _wd.DebugHoldAsync(Arg(2).Equals("usb3", StringComparison.OrdinalIgnoreCase)))
                    return AgentJson.Error("the D-Link has not been seen yet");
                var f = _wd.FlapState;
                return AgentJson.Ok(new { restarts = f.Restarts, held = f.Held, switchedOff = f.SwitchedOff });
            }
            case "usbctl":
            {
                var dongle = Dongle();
                if (dongle == null) return AgentJson.Error("the D-Link has not been seen yet");
                var ctrl = UsbModeControl.ExclusiveController(dongle.PnpId, out var why);
                var sub = Arg(1).ToLowerInvariant();
                if (sub.Length == 0) return AgentJson.Ok(new { controller = ctrl, why, usb = UsbObject(dongle) });
                if (ctrl == null) return AgentJson.Error("refused: " + why);
                if (!(sub is "restart" or "cycle")) return AgentJson.Error("usbctl [restart|cycle]");
                var steps = await _wd.RunExclusiveAsync("debug: usbctl " + sub, async () =>
                {
                    var l = new List<string>();
                    if (sub == "restart") l.Add(UsbModeControl.PnpUtil("restart", ctrl));
                    else
                    {
                        l.Add(UsbModeControl.PnpUtil("disable", ctrl));
                        await Task.Delay(5000, ct);
                        l.Add(UsbModeControl.PnpUtil("enable", ctrl));
                    }
                    await Task.Delay(4000, ct);
                    return l;
                });
                return AgentJson.Ok(new { controller = ctrl, steps, usb = UsbObject(dongle) });
            }
            case "usbmode":
            {
                var dongle = Dongle();
                if (dongle == null) return AgentJson.Error("the D-Link has not been seen yet");
                if (parts.Length > 1)
                {
                    var mode = Arg(1).ToLowerInvariant();
                    if (!UsbModeControl.IsMode(mode)) return AgentJson.Error("usbmode [driver|usb2|usb3]");
                    if (UsbModeControl.Set(dongle.Guid, mode) is string err) return AgentJson.Error(err);
                }
                return AgentJson.Ok(UsbObject(dongle));
            }
            case "reload":
            {
                if (_reload == null) return AgentJson.Error("reload is not available");
                var err = _reload(parts.Length > 1 ? Rest(1) : null);
                return err == null ? AgentJson.Ok(new { reloading = true }) : AgentJson.Error(err);
            }
        }
        return AgentJson.Error("unknown command: " + cmd + "; try: help");
    }

    private async Task<string> WaitAsync(string what, double seconds, CancellationToken ct)
    {
        bool Reached()
        {
            var st = _wd.Status;
            return what switch
            {
                "running" => st.State == OverallState.Running,
                "stopped" => st.State == OverallState.Stopped,
                // nothing in progress and no retry pending
                "settled" => st.State is OverallState.Running or OverallState.Stopped or OverallState.Error,
                _ => true,
            };
        }
        if (what is not ("running" or "stopped" or "settled")) return AgentJson.Error("wait <running|stopped|settled> [seconds]");
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (!Reached() && DateTime.UtcNow < until) await Task.Delay(500, ct);
        return AgentJson.Write(new Dictionary<string, object?> { ["ok"] = Reached(), ["result"] = StatusObject() });
    }

    // ================================================================ status

    private object StatusObject()
    {
        var st = _wd.Status;
        var dbg = _wd.Debug;
        var s = _wd.Settings;
        return new
        {
            time = st.Time.ToString("HH:mm:ss"),
            state = st.State.ToString(),
            st.Headline,
            st.Detail,
            busy = st.BusyText,
            desiredOn = _wd.DesiredOn,
            held = _wd.DongleHeld,
            sharingDriver = IcsNatDriver.Probe().ToString(),
            sharingDriverHeld = _wd.SharingDriverStuck,
            usb3 = s.Usb3,
            usb = st.Usb?.Text,
            engine = new { setting = st.Engine, direct = st.Direct, fallback = st.DirectFallback, channel = s.Channel.Direct },
            admin = st.IsAdmin,
            hotspot = st.Hotspot == null ? null : new
            {
                state = st.Hotspot.State.ToString(), st.Hotspot.Ssid, band = st.Hotspot.BandText, auth = st.Hotspot.AuthText,
                uplink = st.Hotspot.UplinkName, clients = st.Hotspot.ClientCount, capability = st.Hotspot.CapabilityProblem, error = st.Hotspot.Error,
            },
            dongle = DongleObject(st.Dongle),
            go = st.Go == null ? null : new { st.Go.Name, st.Go.Mac, ip = st.Go.Ip?.ToString(), st.Go.IfIndex, onDongle = st.GoOnDongle },
            beacon = st.Beacon?.Summary ?? st.BeaconNote,
            beaconRadio = st.Beacon?.Radio?.Text,
            dhcp = new { provider = st.Dhcp.Provider.ToString(), st.Dhcp.Text },
            nat = new { provider = st.Nat.Provider.ToString(), st.Nat.Text, st.Nat.Ok },
            uplink = st.UplinkName,
            clients = st.Clients.Select(c => new { c.Mac, c.Ip, c.HostName, c.Online }).ToList(),
            hints = st.Hints,
            pin = st.Pin == null ? null : new { phase = st.Pin.Phase.ToString(), st.Pin.Ssid, st.Pin.StaChannel, st.Pin.Text },
            driver = st.Driver.ShortText,
            retry = new
            {
                dbg.Failures, retryIn = Math.Round(dbg.RetryInSeconds, 1), dbg.LastError, dbg.Starting, dbg.WfdTried, dbg.RadioOffRetries, dbg.WentOff, dbg.EnableFailures,
                dongleArrived = Ago(dbg.DongleArrivedUtc), wfdMoved = Ago(dbg.WfdMovedUtc), icsRestarted = Ago(dbg.IcsRestartedUtc),
            },
            settings = new { s.Band, s.Auth, pin = s.Channel.PinSsid, internet = s.Internet.Allow, s.StartHotspotOnLaunch, dhcp = s.Dhcp.Mode, nat = s.Nat.Mode },
            ics = IcsObject(),
            logSeq = _log.LastSeq,
        };
    }

    private static readonly string[] DebugServices = { UsbModeControl.SwitchService, IcsHealth.Service };

    private DongleInfo? _lastDongle;

    /// <summary>The D-Link, or the one last seen: while it re-enumerates it is gone for a moment, its driver key is not.</summary>
    private DongleInfo? Dongle() => _lastDongle = DongleInfo.Find() ?? _wd.Status.Dongle ?? _lastDongle;

    private static string? Ago(DateTime? utc) => utc is DateTime t ? Math.Round((DateTime.UtcNow - t).TotalSeconds, 1) + " s ago" : null;

    private static object? DongleObject(DongleInfo? d) => d == null ? null : new
    {
        d.Name, d.Description, d.Mac, d.IfIndex, disabled = d.IsDisabled, d.State, d.MediaConnectState, driver = d.DriverVersion,
        started = AdapterControl.IsStarted(d.PnpId), problem = AdapterControl.Problem(d.PnpId), arrived = Ago(AdapterControl.LastArrivalUtc(d.PnpId)),
        wfdPorts = WfdRole.WfdPorts(d.PnpId),
        usb = UsbObject(d),
    };

    private static object UsbObject(DongleInfo d)
    {
        var link = UsbModeControl.Link(d.PnpId);
        var m = UsbModeControl.Read(d.Guid);
        return new
        {
            link = link?.Text, port = link?.Port, superSpeedCapable = link?.SuperSpeedCapable, connectorHasUsb3 = link?.ConnectorHasUsb3,
            mode = m?.Mode, forced = m?.Forced, driverTarget = m?.Target, driverCurrent = m?.Current,
        };
    }

    private static object IcsObject()
    {
        var ics = IcsHealth.Read();
        return new { state = ics.StateText, pid = ics.ProcessId, started = Ago(ics.StartedUtc) };
    }

    private object Probe()
    {
        var dongle = DongleInfo.Find();
        var wireless = WfdRole.WirelessAdapters().Select(a => new
        {
            a.Name, a.Description, a.Mac, disabled = a.IsDisabled, connected = a.IsConnected, wfdPorts = WfdRole.WfdPorts(a.PnpId),
            started = AdapterControl.IsStarted(a.PnpId), problem = AdapterControl.Problem(a.PnpId), arrived = Ago(AdapterControl.LastArrivalUtc(a.PnpId)),
            isDongle = dongle != null && Util.MacUtil.SameRadio(a.Mac, dongle.Mac),
        }).ToList();
        var routes = new List<object>();
        try
        {
            foreach (var n in NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus == OperationalStatus.Up))
            {
                var gw = n.GetIPProperties().GatewayAddresses.Where(g => g.Address.AddressFamily == AddressFamily.InterNetwork).Select(g => g.Address.ToString()).ToList();
                if (gw.Count > 0) routes.Add(new { n.Name, type = n.NetworkInterfaceType.ToString(), gateways = gw });
            }
        }
        catch { }
        object Svc(string name)
        {
            var s = ServiceUtil.Get(name);
            return new { name, state = s?.State ?? "(none)", start = s?.StartMode, pid = s?.ProcessId };
        }
        return new
        {
            dongle = DongleObject(dongle),
            dongleUsbWithoutDriver = dongle == null ? DongleInfo.FindUsbWithoutDriver() : null,
            wireless,
            defaultGateways = routes,
            hotspot = _wd.Controller.StateQuiet().ToString(),
            vpn = VpnDetector.Detect().Select(v => v.Display).ToList(),
            services = new[] { Svc(IcsHealth.Service), Svc("icssvc"), Svc("WlanSvc"), Svc("RTUsbSwSrvc") },
            icsRecords = IcsRepair.ReadRecords().Select(r => new { r.Name, r.IsPublic, r.IsPrivate, r.AdapterExists }).ToList(),
            icsDhcp = IcsRepair.DhcpBindings().Select(b => new { ip = b.Ip.ToString(), b.Adapter }).ToList(),
        };
    }

    /// <summary>A physical wireless adapter by name ("dongle" = the D-Link). Anything else, the wired connection included, is refused.</summary>
    private static (AdapterRef Ref, bool Connected)? FindWireless(string name, out string why)
    {
        why = "";
        if (name.Equals("dongle", StringComparison.OrdinalIgnoreCase))
        {
            var d = DongleInfo.Find();
            if (d == null) { why = "the D-Link is not present"; return null; }
            return (d.Ref, d.MediaConnectState == 1);
        }
        var a = WfdRole.WirelessAdapters().FirstOrDefault(x => x.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (a == null) { why = "not a wireless adapter: \"" + name + "\" (only wireless adapters can be switched here)"; return null; }
        return (a.Ref, a.IsConnected);
    }
}
