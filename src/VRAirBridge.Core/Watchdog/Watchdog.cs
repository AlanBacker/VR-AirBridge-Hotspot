using System.Management;
using System.Net;
using Microsoft.Win32;
using VRAirBridge.Core.Beacon;
using VRAirBridge.Core.Clients;
using VRAirBridge.Core.Dhcp;
using VRAirBridge.Core.Hotspot;
using VRAirBridge.Core.Logging;
using VRAirBridge.Core.Nat;
using VRAirBridge.Core.Net;
using VRAirBridge.Core.Settings;
using VRAirBridge.Core.SystemSetup;
using VRAirBridge.Core.Util;

namespace VRAirBridge.Core;

/// <summary>
/// 看门狗 + 总调度：每隔几秒检查一次热点、D-Link 网卡、热点网卡（GO）、DHCP、NAT 和已连接设备，
/// 热点掉了按 2、4、8…60 秒的退避自动重开；用户点了“停止”就不再自动开。
/// 所有改变系统状态的操作都串行执行（同一时间只有一个操作）。
/// </summary>
public sealed class Watchdog : IDisposable
{
    private readonly SettingsStore _store;
    private readonly AppSettings _s;
    private readonly HotspotController _hc = new();
    private readonly DhcpService _dhcp;
    private readonly NatManager _nat;
    private readonly ChannelPin _pin;
    private readonly bool _isAdmin;
    private readonly string _exePath;
    private readonly SemaphoreSlim _op = new(1, 1);
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly object _statusLock = new();
    private CancellationTokenSource? _cts;
    private Task? _loop;

    // 热点状态跟踪
    private int _failures;
    private DateTime _nextRetry = DateTime.MinValue;
    private DateTime? _onSince;
    private HotspotState _lastState = HotspotState.Unknown;
    private string? _lastError;
    private bool _starting;
    private string? _busy;
    private bool _wrongAdapterHandled;
    private DateTime? _goNoIpSince;
    private bool _goIpFallbackDone;
    private bool? _hadDongle;
    private string? _lastDongleProblem;
    private DateTime? _dongleSince;

    // 开热点前的自动检查：Wi-Fi Direct 是否在 D-Link 上（每次插上 / 点“启动热点”最多自动挪一次）、D-Link 收信号是否正常（每次插上查一次）
    private bool _wfdTried;
    private bool _rxChecked;
    private RxReport? _rx;

    // ---- start gating and recovery (see StartPolicy)
    private DateTime? _wfdMovedAt;
    private DateTime? _dongleEnabledAt;
    private DateTime? _icsRestartedAt;
    private int _radioOffRetries;
    private int _wentOff;
    private int _enableFailures;
    private DateTime _enableRetryAt = DateTime.MinValue;
    /// <summary>Why a start is being held back although nothing failed ("the adapter is not ready yet"); shown instead of an error.</summary>
    private string? _waitNote;
    private int _notReadyRounds;

    // ---- Windows' sharing driver is stuck half unloaded (see IcsNatDriver): no hotspot stays on until Windows was restarted
    private readonly IcsNatDriverWatch _icsNat = new();

    // ---- direct access point (see DirectAp): by choice, or instead of Windows' hotspot while its sharing driver is stuck
    private readonly DirectClients _directClients = new();
    /// <summary>The direct access point is used because Windows' connection sharing is stuck (setting "auto").</summary>
    private bool _directFallback;
    /// <summary>
    /// Setting "auto": the direct access point failed to start this often in a row; after <see cref="DirectGiveUpAfter"/>
    /// Windows' own hotspot is used, until the user starts the hotspot or changes its settings.
    /// </summary>
    private int _directFailures;
    private bool _directGaveUp;
    private const int DirectGiveUpAfter = 3;
    /// <summary>That was said already (once per "start hotspot").</summary>
    private bool _directFallbackSaid;
    /// <summary>Once per run: an access point the last run left on the air was looked for.</summary>
    private bool _leftoverChecked;

    // ---- the D-Link keeps restarting by itself (see DongleFlap): nothing may touch it until it was cut from power
    private readonly DongleFlap _flap = new();
    private bool _flapHold;
    private bool _flapDisabled;
    private bool _flapAway;
    private DateTime _flapHoldAt;
    private DateTime? _flapArrival;
    /// <summary>The app switched the D-Link off while it was held; it must not stay off when the hotspot is not wanted.</summary>
    private bool _reenableAfterHold;
    private AdapterRef? _dongleRef;
    /// <summary>Once per arrival of the D-Link: its saved Wi-Fi networks are set to "connect manually".</summary>
    private bool _guardDone;
    /// <summary>Text key of what is shown while the D-Link is held.</summary>
    private string _flapKey = "usb.restartLoop";

    // ---- USB 2.0 / USB 3 (see UsbModePolicy): the start waits until the adapter has settled in the mode the user chose
    private DateTime? _usbWaitSince;
    private string? _usbWaitLogged;
    private string? _usbNote;
    /// <summary>When, and for which values, the adapter was last restarted for the driver tweaks (a value that does not stay must not restart it for ever).</summary>
    private DateTime _tweakRestartAt = DateTime.MinValue;
    private string _tweakRestartFor = "";

    private string TweakSignature() => string.Join(";", DriverTweaks.Wanted(_s.Tweaks).OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase).Select(p => p.Key + "=" + p.Value));
    /// <summary>Until then the adapter may be away for a few seconds: its driver is switching the USB mode.</summary>
    private DateTime _usbSwitchUntil = DateTime.MinValue;
    private bool UsbSwitching => DateTime.UtcNow < _usbSwitchUntil;
    /// <summary>Restarts that count as "it keeps restarting": fewer while the app itself asked for USB 3.</summary>
    private int FlapNeed => _s.Usb3 ? DongleFlap.RestartsUsb3 : DongleFlap.Restarts;

    // 驱动
    private DriverState _driver = new(DriverStateKind.DongleNotPresent);
    private DriverStateKind? _lastDriverKind;

    // 信标
    private BeaconResult? _beacon;
    private string? _beaconNote;
    private bool _beaconRunning;
    private DateTime? _beaconDueAt;
    private int _beaconMisses;

    // 设备
    private sealed class ClientState
    {
        public DateTime FirstSeen;
        public DateTime LastSeen;
        public bool Online;
        public bool JoinNotified;
        public List<string> HostNames = new();
    }
    private readonly Dictionary<string, ClientState> _clients = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTime> _hintNotified = new();

    // ---- VPN conflict: ICS turns on IPv4 forwarding on the uplink, and full-tunnel VPNs (WireGuard...) then lose their connection
    private List<VpnAdapter> _vpn = new();
    private readonly HashSet<string> _vpnSeen = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>VPN adapters the user saw in the start dialog and started the hotspot anyway (no notification for them).</summary>
    private readonly HashSet<string> _vpnAccepted = new(StringComparer.OrdinalIgnoreCase);

    // ---- after the hotspot stops: ICS sharing / IPv4 forwarding that did not go back off (null = nothing left)
    private volatile SharingReport? _sharingLeft;
    private DateTime _sharingRecheckAt;
    /// <summary>Revert checks sharing itself: the next on → off change does not start another check.</summary>
    private bool _skipStopCheck;
    /// <summary>Taking back the WinNAT and the IPv4 forwarding after a stop: tries so far, and when the next one is due.</summary>
    private int _natReleaseTries;
    private DateTime _natReleaseAt = DateTime.MinValue;
    private int _sharingGen;

    // ---- join monitor: WLAN AutoConfig events + IP evidence explain why a device could not join
    private readonly JoinTracker _joins = new();
    private readonly HotspotInterfaceFilter _joinFilter = new();
    private ClientJoinMonitor? _joinMonitor;
    private bool _joinMonitorTried;
    private bool _joinWasOn;

    private AppStatus _status = new() { Headline = Loc.T("watchdog.checking") };

    public event Action<AppStatus>? StatusChanged;
    public event Action<Notification>? Notify;
    /// <summary>D-Link 插上了但没有驱动（每次插上只触发一次，启动时也会触发）。界面据此弹出“立即安装 / 稍后”。</summary>
    public event Action<DriverState>? DriverMissing;

    public Watchdog(SettingsStore store, AppSettings settings, string exePath, bool isAdmin)
    {
        _store = store;
        _s = settings;
        ChannelInfo.DfsUsable = DriverTweaks.DfsAllowed(_s.Tweaks) && EnginePolicy.Choose(_s.Engine, false, DirectSuits()) == HotspotEngine.Direct;
        _exePath = exePath;
        _isAdmin = isAdmin;
        _dhcp = new DhcpService(() => _s, store.LeasePath);
        _nat = new NatManager(() => _s, SaveSettings);
        _pin = new ChannelPin(() => _s, SaveSettings);
        _pin.Notice += text => Raise(NotifyKind.Warning, ChannelStrings.NotifyTitle, text);
        _hc.Pin = _pin;
        _hc.BeforeStart = BeforeStart;
        _dhcp.LeaseChanged += OnLeaseChanged;
        // the direct access point lives in this process: remember on disk that it runs, and stop it when the process dies of an error
        try { _hc.Direct.MarkerPath = Path.Combine(store.DataDirectory, SettingsStore.DirectMarkerFileName); } catch { }
        try { _directResumePath = Path.Combine(store.DataDirectory, SettingsStore.DirectResumeFileName); } catch { }
        AppDomain.CurrentDomain.UnhandledException += (_, _) => _hc.Direct.StopIfIdle();
        AppDomain.CurrentDomain.ProcessExit += (_, _) => _hc.Direct.StopIfIdle();
    }

    /// <summary>用户希望热点开着（点了“启动”或设置了启动时自动开）。</summary>
    public bool DesiredOn { get; private set; }
    public bool IsAdmin => _isAdmin;
    public AppStatus Status { get { lock (_statusLock) return _status; } }
    public AppSettings Settings => _s;
    public HotspotController Controller => _hc;
    public DhcpService Dhcp => _dhcp;
    public BeaconResult? LastBeacon => _beacon;
    public string? LastBeaconNote => _beaconNote;
    public ChannelPin Pin => _pin;
    public string DataDirectory => _store.DataDirectory;

    public void SaveSettings()
    {
        try { _store.Save(_s); }
        catch (Exception ex) { Logger.Error(Loc.T("watchdog.failedSaveConfigJson") + ex.Message); }
    }

    // ================================================================ 初始化

    /// <summary>
    /// 第一次运行：如果 Windows 移动热点里已经是 “AirBridge-” 开头的热点名（之前的脚本设置过），沿用它和它的密码，
    /// 已配对的设备不用重新输入密码；否则生成 “AirBridge-网卡MAC后4位” 和 12 位随机密码。
    /// </summary>
    public void EnsureInitialConfig()
    {
        if (AppSettings.Validate(_s.Ssid, _s.Password) == null) { Logger.RegisterSecret(_s.Password); return; }
        var cur = _hc.TryReadCurrentConfig();
        if (cur is { } c && c.Ssid.StartsWith("AirBridge-", StringComparison.OrdinalIgnoreCase) && AppSettings.Validate(c.Ssid, c.Passphrase) == null)
        {
            _s.Ssid = c.Ssid;
            _s.Password = c.Passphrase;
            Logger.RegisterSecret(_s.Password);
            Logger.Info(Loc.T("watchdog.keepingExistingHotspotNamePassword", c.Ssid));
        }
        else
        {
            var last4 = MacUtil.Last4(DongleInfo.Find()?.Mac);
            _s.Ssid = "AirBridge-" + (last4.Length == 4 ? last4 : "VR");
            _s.Password = AppSettings.GeneratePassword(12);
            Logger.RegisterSecret(_s.Password);
            Logger.Info(Loc.T("watchdog.generatedDefaultHotspotNameRandom", _s.Ssid));
        }
        SaveSettings();
    }

    private readonly string? _directResumePath;

    public void Start(bool hotspotOnLaunch)
    {
        if (_loop != null) return;
        // An instance that exited moments ago "leaving the hotspot on" (update, reinstall, restart with administrator
        // rights) had a direct access point, which ended with it: start it again. Windows' own hotspot simply stayed on.
        var boot = DateTime.UtcNow - TimeSpan.FromMilliseconds(Environment.TickCount64);
        if (DirectResume.Take(_directResumePath, DateTime.UtcNow, boot) && !hotspotOnLaunch)
        {
            hotspotOnLaunch = true;
            Logger.Info(Loc.T("direct.resuming"));
        }
        try
        {
            var snap = _hc.GetSnapshot();
            DesiredOn = hotspotOnLaunch || snap.State == HotspotState.On;
            if (snap.State == HotspotState.On && !hotspotOnLaunch) Logger.Info(Loc.T("watchdog.hotspotAlreadyRunningWatchdogTakes"));
        }
        catch { DesiredOn = hotspotOnLaunch; }

        // channel pinning is what resets the D-Link (see ChannelPin.Available): a saved setting is cleared, with a notice
        if (!ChannelPin.Available && (_s.Channel.PinSsid ?? "").Trim().Length > 0) _pin.DisableForGood(ChannelStrings.PinResetsAdapter);

        if (_isAdmin)
        {
            Task.Run(() =>
            {
                var chk = FirewallManager.Check(_exePath);
                if (!chk.AllOk) FirewallManager.EnsureRules(_exePath);
            });
        }
        _cts = new CancellationTokenSource();
        _loop = Task.Run(() => LoopAsync(_cts.Token));
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await _op.WaitAsync(ct);
                try { await TickAsync(ct); }
                finally { _op.Release(); }
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex) { Logger.Error(Loc.T("watchdog.watchdogError") + ex.Message); Logger.Debug(ex.ToString()); }
            try { await _wake.WaitAsync(TimeSpan.FromSeconds(Math.Clamp(_s.WatchdogIntervalSeconds, 2, 30)), ct); }
            catch (OperationCanceledException) { break; }
        }
    }

    public void Wake()
    {
        try { _wake.Release(); } catch (SemaphoreFullException) { }
    }

    private static int Backoff(int failures) => (int)Math.Min(60, Math.Pow(2, Math.Max(1, failures)));

    // ================================================================ 每个周期

    private async Task TickAsync(CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var dongle = DongleInfo.Find();
        // 告诉热点控制器哪块是 D-Link：它绝不能被当作上行（拔掉时保留上次的，避免误判）
        if (dongle != null) _hc.SetDongle(dongle.Guid, dongle.Mac);
        if (dongle != null && !string.IsNullOrEmpty(dongle.PnpId)) _dongleRef = dongle.Ref;
        await TrackFlapAsync(dongle, now, ct);
        TrackDongle(dongle);
        TrackDriver(dongle);
        if (!_leftoverChecked)
        {
            _leftoverChecked = true;
            try { _hc.ClearLeftoverDirect(); } catch (Exception ex) { Logger.Debug("leftover: " + ex.Message); }
        }
        var snap = _hc.GetSnapshot();
        bool on = snap.State == HotspotState.On;

        // off and meant to be (stopped in the app or in Windows, or left over from a run that ended badly): the WinNAT
        // and the IPv4 forwarding this app set up for internet access are taken back, before the check below looks
        if (on) { _natReleaseTries = 0; _natReleaseAt = DateTime.MinValue; }
        else if (snap.State == HotspotState.Off && !DesiredOn) ReleaseNat(now);

        if (snap.State != _lastState)
        {
            if (_lastState != HotspotState.Unknown || snap.State == HotspotState.On)
                Logger.Write(snap.State == HotspotState.On ? LogLevel.Ok : LogLevel.Info, Loc.T("watchdog.hotspotState") + HotspotController.StateText(snap.State));
            if (_lastState == HotspotState.On && !on && DesiredOn)
            {
                bool shortLived = _onSince != null && now - _onSince < TimeSpan.FromSeconds(60);
                if (shortLived) _failures++;
                _nextRetry = now.AddSeconds(Backoff(_failures));
                Logger.Warn(Loc.T("watchdog.hotspotStoppedUnexpectedlyRestartingAutomatically", Backoff(_failures)));
                Raise(NotifyKind.Warning, Loc.T("watchdog.hotspotStoppedUnexpectedly"), Loc.T("watchdog.restartingAutomaticallyS", Backoff(_failures)));
            }
            // 热点从开变为关：上一次的信标结果已过期，清掉（下次开启会重新核对）
            if (_lastState == HotspotState.On && !on) { _beacon = null; _beaconNote = null; _beaconMisses = 0; }
            // stopped on purpose (in the app or in Windows): make sure ICS sharing and IPv4 forwarding went back off
            if (_lastState == HotspotState.On && !on && !DesiredOn)
            {
                if (_skipStopCheck) _skipStopCheck = false;
                else StartSharingCheck();
            }
            _lastState = snap.State;
        }

        if (on)
        {
            _skipStopCheck = false;
            _onSince ??= now;
            if (_failures > 0 && now - _onSince > TimeSpan.FromSeconds(60)) { _failures = 0; Logger.Debug(Loc.T("watchdog.hotspotHasBeenStable60")); }
            _beaconDueAt ??= _beacon == null && !_beaconRunning ? now.AddSeconds(BeaconChecker.RetrySeconds(_beaconMisses)) : null;
        }
        else
        {
            _onSince = null;
            _wrongAdapterHandled = false;
            _goIpFallbackDone = false;
            _goNoIpSince = null;
            _beaconDueAt = null;
            _beaconMisses = 0;
            // 热点被别处关掉、也不打算重开：断开钉住用的 D-Link 连接
            if (!DesiredOn && _pin.Active) _pin.Release(Loc.T("watchdog.hotspotStopped"));
        }

        // ---- VPN: before the hotspot starts and while it runs; leftovers of the last stop
        TrackVpn(DesiredOn || on);
        RecheckSharing(on, now);

        // ---- 需要时启动热点
        if (DesiredOn && !on && snap.State != HotspotState.InTransition)
        {
            var problem = dongle == null
                ? (_driver.Kind == DriverStateKind.PresentNoDriver
                    ? DriverStrings.StartNeedsDriver
                    : Loc.T("watchdog.dLinkDwaF18Adapter"))
                : null;
            // A start of Windows' hotspot with the sharing driver stuck only switches the D-Link on and off: Windows ends it
            // a second later. The direct access point does not use that driver, so "auto" starts that one instead (it is
            // the first choice of "auto" anyway, wherever it suits).
            bool natWait = false;
            if (_flapHold) problem = Loc.T(_flapKey);
            else if (dongle == null && UsbSwitching) { problem = null; natWait = true; }   // away for a moment: its driver switches the USB mode
            else
            {
                bool stuck = false;
                bool suits = DirectSuits();
                // Windows' connection sharing matters only where Windows' own hotspot would be used
                if (EnginePolicy.Choose(_s.Engine, false, suits) == HotspotEngine.Windows)
                {
                    if (_isAdmin && _icsNat.Update(IcsNatDriver.Probe(), DateTime.UtcNow)) stuck = true;
                    else if (_icsNat.Pending) natWait = true;
                }
                var engine = EnginePolicy.Choose(_s.Engine, stuck, suits);
                if (engine == HotspotEngine.Direct && !DirectAp.Available) engine = HotspotEngine.Windows;
                _hc.Engine = engine;
                ChannelInfo.DfsUsable = engine == HotspotEngine.Direct && DriverTweaks.DfsAllowed(_s.Tweaks);   // Windows' own hotspot never uses a radar channel
                _directFallback = stuck && engine == HotspotEngine.Direct;
                if (stuck && engine != HotspotEngine.Direct) problem = StuckText();
                else if (!natWait && dongle != null && dongle.IsDisabled)
                {
                    problem = await EnableDongleAsync(dongle, ct);
                    if (problem == null) dongle = DongleInfo.Find() ?? dongle;
                }
                if (_directFallback && problem == null && dongle != null && !_directFallbackSaid)
                {
                    _directFallbackSaid = true;
                    Logger.Warn(Loc.T("direct.fallback"));
                    Raise(NotifyKind.Warning, Loc.T("direct.fallbackTitle"), Loc.T("direct.fallback"));
                }
            }
            if (problem != null)
            {
                if (_lastDongleProblem != problem) { _lastDongleProblem = problem; Logger.Error(problem); Raise(NotifyKind.Error, Loc.T("watchdog.cannotStartHotspot"), problem); }
                _lastError = problem;
            }
            else if (!natWait && DateTime.UtcNow >= _nextRetry)
            {
                _lastDongleProblem = null;
                await TryStartAsync(dongle!, ct);
                snap = _hc.GetSnapshot();
                on = snap.State == HotspotState.On;
                if (on) { _onSince ??= DateTime.UtcNow; _lastState = HotspotState.On; }
            }
        }

        // ---- 热点网卡（GO）
        var go = NetworkInfo.FindGoAdapter(dongle?.Mac);
        if (!on) go = null;
        bool? goOnDongle = go != null && dongle != null ? MacUtil.SameRadio(go.Mac, dongle.Mac) : null;

        // ---- 钉住信道（实验）：热点仍在 D-Link 上、信标信道 == D-Link 连接的信道，否则回退
        if (on && _pin.Active && !_starting)
        {
            var why = _pin.Verify(on, go != null ? goOnDongle : null, _beacon);
            if (why != null)
            {
                await PinFallbackAsync(why, ct);
                snap = _hc.GetSnapshot();
                on = snap.State == HotspotState.On;
                go = on ? NetworkInfo.FindGoAdapter(dongle?.Mac) : null;
                goOnDongle = go != null && dongle != null ? MacUtil.SameRadio(go.Mac, dongle.Mac) : null;
            }
        }

        // never while the D-Link is restarting by itself: switching adapters then only makes it worse
        if (on && go != null && goOnDongle == false && !_wrongAdapterHandled && !_flapHold && _flap.Count(DateTime.UtcNow) == 0)
        {
            _wrongAdapterHandled = true;
            await HandleWrongAdapterAsync(go, dongle!, ct);
            go = NetworkInfo.FindGoAdapter(dongle?.Mac);
            goOnDongle = go != null && dongle != null ? MacUtil.SameRadio(go.Mac, dongle.Mac) : null;
        }

        if (on && go != null && !go.HasUsableIp)
        {
            // The time now, not the time this round began: starting the hotspot can take 20 s inside one round, and the
            // address was then set a second after the start, while ICS was still setting the adapter up (2026-12-19).
            var t = DateTime.UtcNow;
            _goNoIpSince ??= t;
            // nobody else gives the direct access point's adapter an address: no reason to wait for Windows' sharing
            double wait = _hc.DirectActive ? Math.Min(3, StartPolicy.GoIpFallbackSeconds) : StartPolicy.GoIpFallbackSeconds;
            if ((t - _goNoIpSince.Value).TotalSeconds > wait && _isAdmin && !_goIpFallbackDone)
            {
                _goIpFallbackDone = true;
                AssignGoIpFallback(go);
                go = NetworkInfo.FindGoAdapter(dongle?.Mac);
            }
        }
        else _goNoIpSince = null;

        // ---- DHCP / NAT
        var uplink = NetworkInfo.GetUplink(snap.UplinkAdapterId);
        bool direct = on && _hc.DirectActive;
        var dhcpSt = _dhcp.Reconcile(go, uplink, on, _isAdmin, direct);
        var natSt = on && go != null
            ? _nat.Reconcile(go, uplink, dhcpSt.Provider == DhcpProvider.Ics, _isAdmin)
            : new NatStatus(NatProvider.None, Loc.T("watchdog.notRunning"), false);

        // ---- 信标核对
        if (on && go != null && dongle != null && _beaconDueAt != null && now >= _beaconDueAt && !_beaconRunning)
        {
            _beaconDueAt = null;
            _ = RunBeaconAsync(go.Mac, dongle.Guid, CancellationToken.None);
        }

        // ---- 设备列表
        // the direct access point has no device list of its own: who shows signs of life on its network is connected
        if (direct)
        {
            var present = go?.Ip != null && go.Mask != null && go.HasUsableIp
                ? _directClients.Update(go.Ip, go.Mask, _dhcp.Leases.All(), IpHelper.GetNeighbors(go.IfIndex), DateTime.UtcNow)
                : new List<TetheringClientInfo>();
            snap = snap with { Clients = present, ClientCount = present.Count };
        }
        else if (!on) _directClients.Reset();
        var rows = UpdateClients(snap, go, now);

        // ---- 加入过程诊断（密码 / 握手后断开 / 拿不到 IP / 反复重连）
        try { TrackJoins(snap, go, dhcpSt, on, now); }
        catch (Exception ex) { Logger.Debug("join monitor: " + ex.Message); }

        // ---- 提示
        var hints = BuildHints(snap, go, goOnDongle, dhcpSt, natSt, rows, now);

        Publish(snap, dongle, go, goOnDongle, dhcpSt, natSt, uplink, rows, hints);
    }

    /// <summary>每个周期用已查到的信息判断驱动状态；D-Link 插上但没驱动时，每次插上只提醒一次。</summary>
    private void TrackDriver(DongleInfo? dongle)
    {
        var usb = dongle == null ? DongleInfo.FindUsbWithoutDriver() : null;
        var d = DriverInstaller.FromProbe(dongle, usb);
        _driver = d;
        if (d.Kind != _lastDriverKind)
        {
            if (d.Kind == DriverStateKind.PresentNoDriver)
            {
                Logger.Warn(DriverStrings.InlineWarning);
                Raise(NotifyKind.Warning, DriverStrings.NotifyTitle, DriverStrings.NotifyText);
                try { DriverMissing?.Invoke(d); } catch { }
            }
            else if (_lastDriverKind == DriverStateKind.PresentNoDriver && d.IsInstalled)
                Logger.Ok(Loc.T("watchdog.dLinkDriverReady") + d.ShortText);
            _lastDriverKind = d.Kind;
        }
    }

    // ================================================================ 钉住信道（实验）回退

    private async Task PinFallbackAsync(string why, CancellationToken ct)
    {
        var ssid = _pin.Status.Ssid ?? (_s.Channel.PinSsid ?? "").Trim();
        Logger.Warn(string.Format(ChannelStrings.PinFallbackLog, why));
        _starting = true;
        PublishBusy(Loc.T("watchdog.fallingBackRestartingHotspotWithout"));
        try
        {
            _dhcp.StopServer(Loc.T("watchdog.channelPinFallback"));
            try { await _hc.StopAsync(ct); }   // StopAsync 会断开 D-Link 的连接、恢复跃点数
            catch (Exception ex) when (ex is not OperationCanceledException) { Logger.Warn(Loc.T("watchdog.failedStopHotspotDuringFallback") + ex.Message); _pin.Release(Loc.T("watchdog.fallback")); }
            _pin.Suppress(ssid, ChannelStrings.PinFallback);
            // Not started here: dropping the D-Link's connection can make it re-enumerate (USB mode switch), so the next
            // round starts the hotspot through the normal path, which waits until the adapter has settled.
            DesiredOn = true;
            _lastState = HotspotState.Off;   // stopped on purpose: not "stopped unexpectedly"
            _nextRetry = DateTime.UtcNow.AddSeconds(2);
            _beacon = null;
            _beaconDueAt = DateTime.UtcNow.AddSeconds(8);
            _wrongAdapterHandled = false;
        }
        finally
        {
            _starting = false;
            _busy = null;
        }
    }

    private void TrackDongle(DongleInfo? d)
    {
        bool has = d != null;
        if (has && _hadDongle != true)
        {
            // 程序启动时 D-Link 早就插着了；运行中新插上的，Wi-Fi Direct 要几秒才出来
            _dongleSince = _hadDongle == null ? DateTime.MinValue : DateTime.UtcNow;
            _wfdTried = false;
            _rxChecked = false;
            _rx = null;
            _wrongAdapterHandled = false;
            _guardDone = false;
        }
        else if (!has) _dongleSince = null;
        if (_hadDongle == true && !has)
        {
            // while it is held for restarting by itself, its coming and going was already explained;
            // while its driver switches the USB mode it is away for a few seconds, as announced
            if (!_flapHold && !UsbSwitching)
            {
                Logger.Error(Loc.T("watchdog.dLinkAdapterWasUnplugged"));
                Raise(NotifyKind.Error, Loc.T("watchdog.dLinkAdapterDroppedOut"), Loc.T("watchdog.dLinkDwaF18Not"));
            }
            // It left shortly after it joined the pinned network: that connection is what resets it (the driver's USB mode
            // switch). Pinning is switched off for good, otherwise every start ends the same way.
            if (_pin.SecondsSincePinned is double pinned && pinned < 90) _pin.DisableForGood(ChannelStrings.PinResetsAdapter);
        }
        else if (_hadDongle == false && has)
        {
            if (!_flapHold && !UsbSwitching) Logger.Ok(Loc.T("watchdog.dLinkAdapterDetected"));
            _nextRetry = DateTime.MinValue;
            _failures = 0;
            _radioOffRetries = 0;
            _notReadyRounds = 0;
        }
        _hadDongle = has;
    }

    /// <summary>The D-Link was found restarting by itself and is held (no start, no switching) until it was re-plugged.</summary>
    public bool DongleHeld => _flapHold;

    /// <summary>Windows' sharing driver was found stuck (see <see cref="IcsNatDriver"/>): starts are held until Windows was restarted.</summary>
    public bool SharingDriverStuck => _icsNat.Stuck;

    /// <summary>
    /// Sees a D-Link that restarts by itself over and over (<see cref="DongleFlap"/>) and then stops everything that touches
    /// it: no hotspot start, no adapter switching. With administrator rights the adapter is switched off, the only thing
    /// that ends the restarts (2026-12-24: several hundred of them in half an hour); it is switched back on when it was
    /// unplugged and plugged back in, or when the user clicks Start.
    /// </summary>
    private async Task TrackFlapAsync(DongleInfo? dongle, DateTime now, CancellationToken ct)
    {
        var pnp = _dongleRef?.PnpId;
        if (string.IsNullOrEmpty(pnp)) return;
        DateTime? arrival = AdapterControl.LastArrivalUtc(pnp);   // null = not on the bus right now

        if (!_flapHold)
        {
            if (_reenableAfterHold && dongle != null)
            {
                // when the hotspot is wanted the start switches it back on; otherwise that is done here
                _reenableAfterHold = false;
                if (dongle.IsDisabled && !DesiredOn) await EnableDongleAsync(dongle, ct);
            }
            if (_flap.Note(arrival, now, FlapNeed)) await EnterFlapHoldAsync(pnp, now, ct);
            return;
        }

        bool back;
        if (_flapDisabled)
        {
            // switched off, so it is quiet now. Re-plugged = it was away and is back, or it arrived anew.
            if ((now - _flapHoldAt).TotalSeconds < 8) { _flapArrival = arrival ?? _flapArrival; return; }
            if (arrival == null) { _flapAway = true; return; }
            back = _flapAway || (_flapArrival is DateTime a && arrival > a);
        }
        else
        {
            // could not switch it off: wait until it has been there without a restart for a while
            _flap.Note(arrival, now);
            back = arrival != null && _flap.Count(now) == 0 && AdapterControl.IsStarted(pnp);
        }
        if (!back) return;

        bool wasOff = _flapDisabled;
        _flapHold = false;
        _flapDisabled = false;
        _flapAway = false;
        _flap.Reset();
        _flap.NoteOwnRestart(now);
        if (_lastError == _lastDongleProblem) _lastError = null;
        _lastDongleProblem = null;
        _nextRetry = DateTime.MinValue;
        _failures = 0;
        _notReadyRounds = 0;
        _guardDone = false;
        Logger.Ok(Loc.T(wasOff ? "usb.replugged" : "usb.recovered"));
        _reenableAfterHold = wasOff;   // done by the next round, when Windows lists the adapter again
    }

    private async Task EnterFlapHoldAsync(string pnp, DateTime now, CancellationToken ct, bool debug = false)
    {
        // asked for USB 3 and it keeps restarting: this socket does not hold USB 3 (2026-12-24: back every 13.6 s)
        bool usb3 = _s.Usb3 && !debug;
        _flapKey = usb3 ? "usb.usb3Loop" : "usb.restartLoop";
        _flapHold = true;
        _flapHoldAt = now;
        _flapAway = false;
        _flapDisabled = false;
        _waitNote = null;
        _usbSwitchUntil = DateTime.MinValue;
        _lastDongleProblem = Loc.T(_flapKey);
        _lastError = _lastDongleProblem;
        Logger.Error(_lastDongleProblem);
        Raise(NotifyKind.Error, Loc.T("usb.restartLoopTitle"), _lastDongleProblem);
        if (_isAdmin && _dongleRef != null)
        {
            PublishBusy(Loc.T("usb.restartLoopStopping"));
            try
            {
                // it is only there for a moment at a time: try until the "disabled" mark sticks
                for (int i = 0; i < 10 && !AdapterControl.IsDisabled(pnp); i++)
                {
                    var r = await AdapterControl.SetEnabledAsync(_dongleRef, false);
                    await Task.Delay(r.Method == "gone" ? 700 : 1500, ct);
                }
                _flapDisabled = AdapterControl.IsDisabled(pnp);
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { Logger.Debug("restart loop, disable: " + ex.Message); }
            finally { _busy = null; }
            Logger.Write(_flapDisabled ? LogLevel.Info : LogLevel.Warn, Loc.T(_flapDisabled ? "usb.restartLoopDisabled" : "usb.restartLoopNotDisabled"));
        }
        // back to USB 2.0, so that the adapter works again once it was re-plugged
        if (usb3) Usb3GiveUp(_dongleRef?.Guid);
        _flapArrival = AdapterControl.LastArrivalUtc(pnp);
    }

    /// <summary>USB 3 does not hold: the setting goes back to USB 2.0 and so does the driver (it applies when the adapter next starts).</summary>
    private void Usb3GiveUp(string? guid)
    {
        _s.Usb3 = false;
        _usbWaitSince = null;
        _usbWaitLogged = null;
        if (_isAdmin && !string.IsNullOrEmpty(guid))
        {
            var err = UsbModeControl.Set(guid, UsbModeControl.Usb2);
            if (err == null) _s.Revert.UsbModeLockedFor = guid;
            else Logger.Debug("usb mode: " + err);
        }
        SaveSettings();
        Logger.Warn(Loc.T("usb.usb3SwitchedOff"));
    }

    /// <summary>Debug agent: restarts counted right now, held, switched off by the app.</summary>
    public (int Restarts, bool Held, bool SwitchedOff) FlapState => (_flap.Count(DateTime.UtcNow), _flapHold, _flapDisabled);

    /// <summary>Debug agent: holds the D-Link as if it had just been found restarting by itself. false = no D-Link seen yet.</summary>
    public Task<bool> DebugHoldAsync(bool asUsb3Loop = false) => RunOpAsync("debug: hold", async () =>
    {
        _dongleRef ??= DongleInfo.Find()?.Ref;
        if (string.IsNullOrEmpty(_dongleRef?.PnpId)) return false;
        await EnterFlapHoldAsync(_dongleRef.PnpId, DateTime.UtcNow, CancellationToken.None, debug: !asUsb3Loop);
        return true;
    });

    /// <summary>
    /// Once per arrival of the D-Link, before the hotspot starts: the adapter must never join a Wi-Fi network by itself
    /// (see <see cref="DongleGuard"/>).
    /// </summary>
    private void GuardDongle(DongleInfo dongle)
    {
        if (_guardDone || !_isAdmin) return;
        _guardDone = true;
        try
        {
            if (Guid.TryParse(dongle.Guid, out var g))
            {
                var changed = DongleGuard.MakeProfilesManual(g, out var failed);
                foreach (var name in changed)
                {
                    Logger.Info(Loc.T("guard.profileManual", name));
                    var entry = dongle.Guid + "|" + name;
                    if (!_s.Revert.DongleProfilesMadeManual.Contains(entry)) _s.Revert.DongleProfilesMadeManual.Add(entry);
                }
                if (changed.Count > 0) SaveSettings();
                if (failed.Count > 0) Logger.Warn(Loc.T("guard.profileManualFailed", string.Join(", ", failed)));
                if (DongleGuard.ClientOf(g) is string ssid)
                {
                    Logger.Warn(Loc.T("guard.connectedAsClient", ssid));
                    Raise(NotifyKind.Warning, ChannelStrings.NotifyTitle, Loc.T("guard.connectedAsClient", ssid));
                }
            }
        }
        catch (Exception ex) { Logger.Debug("dongle guard: " + ex.Message); }
    }

    private static bool SameAdapter(string a, string b) =>
        a.Length > 0 && string.Equals(a.Trim('{', '}'), b.Trim('{', '}'), StringComparison.OrdinalIgnoreCase);

    /// <summary>Switches the D-Link off and on again, so that its driver reads its settings anew.</summary>
    private async Task RestartDongleAsync(DongleInfo dongle, CancellationToken ct)
    {
        _flap.NoteOwnRestart(DateTime.UtcNow);
        _usbSwitchUntil = DateTime.UtcNow.AddSeconds(45);
        try
        {
            await AdapterControl.SetEnabledAsync(dongle.Ref, false);
            await Task.Delay(1500, ct);
            var r = await AdapterControl.SetEnabledAsync(dongle.Ref, true);
            if (!r.Ok) Logger.Warn(Loc.T("dongle.failedEnableDLinkAdapter") + r.Trace);
        }
        finally
        {
            _flap.NoteOwnRestart(DateTime.UtcNow);
            _dongleEnabledAt = DateTime.UtcNow;
        }
    }

    /// <summary>
    /// Writes the driver values of the tweaks that are switched on and puts back those of the ones that are not (see
    /// <see cref="DriverTweaks"/>). Returns whether the driver key changed, and what could not be written.
    /// </summary>
    private (bool Changed, IReadOnlyList<string> Failed) ApplyDriverTweaks(DongleInfo dongle)
    {
        var none = new Dictionary<string, string>();
        if (UsbModeControl.Read(dongle.Guid) == null) return (false, Array.Empty<string>());   // no driver key: nothing can be read or remembered
        // values written for another adapter: that one gets them back
        foreach (var other in DriverTweaks.MarkedAdapters().Where(g => !SameAdapter(g, dongle.Guid))) DriverTweaks.Apply(other, none);
        var r = DriverTweaks.Apply(dongle.Guid, DriverTweaks.Wanted(_s.Tweaks));
        if (r.Plan.Writes.Count > 0)
        {
            Logger.Info(Loc.T("tweak.written", DriverTweaks.Describe(_s.Tweaks, driverKeyOnly: true)));
            Logger.Debug("driver values: " + string.Join(", ", r.Plan.Writes.Select(w => w.Name + "=" + (w.Value ?? "(default)"))));
        }
        foreach (var x in r.Failed) Logger.Warn(Loc.T("tweak.writeFailed", x));
        return (r.Changed, r.Failed);
    }

    /// <summary>
    /// Before every start: the driver reads the tweaks' values only when the adapter starts, so the adapter restarts once
    /// when they changed. false = it restarts now, the next round goes on.
    /// </summary>
    private async Task<bool> EnsureDriverTweaksAsync(DongleInfo dongle, CancellationToken ct)
    {
        if (!_isAdmin) return true;
        var (changed, _) = ApplyDriverTweaks(dongle);
        if (!changed) return true;
        if (DateTime.UtcNow - _tweakRestartAt < TimeSpan.FromMinutes(3) && _tweakRestartFor == TweakSignature())
        {
            // the same values written a moment ago and different again: the driver changes them back by itself, restarting again would not end
            Logger.Warn(Loc.T("tweak.notKept"));
            return true;
        }
        _tweakRestartAt = DateTime.UtcNow;
        _tweakRestartFor = TweakSignature();
        PublishBusy(Loc.T("tweak.restartingAdapter"));
        await RestartDongleAsync(dongle, ct);
        _nextRetry = DateTime.UtcNow.AddSeconds(2);
        return false;
    }

    // ------------------------------------------------------------------ radar channels: the driver's region

    /// <summary>The hotspot that starts next is the direct one on a radar channel.</summary>
    private bool WantsRadarRegion() =>
        _hc.Engine == HotspotEngine.Direct && DirectApFormat.BandId(_s.Band) == DirectApFormat.Band5
        && DirectApFormat.IsRadarOffered(DirectApFormat.ChannelToUse(_s.Channel.Direct, 0, DriverTweaks.DfsAllowed(_s.Tweaks)));

    /// <summary>
    /// The running driver of this D-Link still has the region of the radar channels: the app set it, and the adapter has
    /// not started anew since (only Windows' own note of that counts: this app may have been restarted meanwhile).
    /// </summary>
    private bool RadarRegionActive(DongleInfo dongle)
    {
        var r = _s.Revert;
        if (r.RadarRegionFor.Length == 0) return false;
        DateTime? arrived = AdapterControl.LastArrivalUtc(dongle.PnpId);
        if (_dongleEnabledAt is DateTime own && (arrived == null || own > arrived)) arrived = own;
        bool active = SameAdapter(r.RadarRegionFor, dongle.Guid) && r.RadarRegionAtUtc is DateTime at && !(arrived > at);
        if (!active) ClearRadarRegion();
        return active;
    }

    /// <summary>The driver still has the region of the radar channels, and the hotspot that starts next is not on one.</summary>
    private bool RadarRegionToLeave(DongleInfo? dongle = null)
    {
        if (_s.Revert.RadarRegionFor.Length == 0 || WantsRadarRegion()) return false;
        dongle ??= DongleInfo.Find();
        return dongle != null && !dongle.IsDisabled && RadarRegionActive(dongle);
    }

    private void ClearRadarRegion()
    {
        if (_s.Revert.RadarRegionFor.Length == 0 && _s.Revert.RadarRegionAtUtc == null) return;
        _s.Revert.RadarRegionFor = "";
        _s.Revert.RadarRegionAtUtc = null;
        SaveSettings();
    }

    /// <summary>
    /// Right before a hotspot starts: the direct access point on <paramref name="channel"/> (0 = the driver's choice),
    /// or Windows' own. A radar channel: the running driver is told the region that has them
    /// (<see cref="DriverControl.SetRegion"/>). Anything else while the driver still has that region: not now, because
    /// the driver would refuse the channel and then choose a radar channel by itself; the next round restarts the
    /// adapter first.
    /// </summary>
    private string? BeforeStart(bool direct, int channel)
    {
        bool radar = direct && DirectApFormat.IsRadarOffered(channel);
        if (!radar && _s.Revert.RadarRegionFor.Length == 0) return null;   // the usual case: nothing to look up
        var dongle = DongleInfo.Find();
        if (dongle == null || dongle.IsDisabled) return null;
        if (!radar) return RadarRegionActive(dongle) ? Loc.T("radar.restoring") : null;
        if (!_isAdmin) { Logger.Warn(Loc.T("radar.failed", Loc.T("tweak.needAdmin"))); return null; }
        // the note first: once the command is out the driver may have the region, whatever comes back
        _s.Revert.RadarRegionFor = dongle.Guid;
        _s.Revert.RadarRegionAtUtc = DateTime.UtcNow;
        SaveSettings();
        var (sent, err) = DriverControl.SetRegion(dongle.Guid, dongle.DriverVersion, DriverControl.RadarRegion);
        if (!sent) ClearRadarRegion();
        if (err == null) Logger.Info(Loc.T("radar.set"));
        else Logger.Warn(Loc.T("radar.failed", err));   // the driver refuses the channel then, and the hotspot starts on a channel of its choice
        return null;
    }

    /// <summary>
    /// The region of the radar channels has none of the ordinary 5 GHz channels, and the driver keeps it until the
    /// adapter restarts. So the adapter is restarted as soon as the hotspot is not to run on a radar channel any more:
    /// when it is stopped, when the app exits, on "Revert", and before a start on another channel.
    /// </summary>
    private async Task RestoreRegionAsync(DongleInfo? dongle, CancellationToken ct)
    {
        dongle ??= DongleInfo.Find();
        if (dongle == null || dongle.IsDisabled || !RadarRegionActive(dongle)) return;   // not there or switched off: it starts anew anyway
        if (!_isAdmin) { Logger.Debug("radar region: no administrator rights, the adapter is not restarted"); return; }
        Logger.Info(Loc.T("radar.restoring"));
        await RestartDongleAsync(dongle, ct);
        ClearRadarRegion();
    }

    /// <summary>
    /// Channel setting "emptiest": the PC's other Wi-Fi adapter scans before the direct access point starts, unless the
    /// last scan is recent. The D-Link itself never scans for this.
    /// </summary>
    private async Task ScanForChannelAsync(DongleInfo dongle, CancellationToken ct)
    {
        if (_hc.Engine != HotspotEngine.Direct || _s.Channel.Direct != DirectApFormat.ChannelEmptiest) return;
        if (DirectApFormat.BandId(_s.Band) != DirectApFormat.Band5) return;
        if (ChannelInfo.Last is { Error: null, ScannerName: not null } last && DateTime.Now - last.Time < TimeSpan.FromMinutes(2)) return;
        PublishBusy(Loc.T("direct.scanning"));
        try { await ChannelInfo.ScanAsync(null, dongle.Guid, allowDongle: false, _s.Ssid, ct); }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { Logger.Debug("channel scan: " + ex.Message); }
    }

    /// <summary>
    /// Before every start: the D-Link's driver is told the USB mode the user chose, and the start waits until the adapter
    /// has settled in it (see <see cref="UsbModePolicy"/>). false = not now, the next round goes on.
    /// </summary>
    private async Task<bool> EnsureUsbModeAsync(DongleInfo dongle, CancellationToken ct)
    {
        if (!_isAdmin) return true;
        var st = UsbModeControl.Read(dongle.Guid);
        if (st == null) return true;
        var link = UsbModeControl.Link(dongle.PnpId);
        var plan = UsbModePolicy.Plan(_s.Usb3, st.Mode, SameAdapter(_s.Revert.UsbModeLockedFor, dongle.Guid), link);

        if (plan.Note == null) _usbNote = null;
        else if (_usbNote != plan.Note)
        {
            _usbNote = plan.Note;
            Logger.Info(Loc.T(plan.Note));   // USB 3 is the default: a USB 2.0 socket is not worth a notification
        }
        if (plan.Write != null)
        {
            var err = UsbModeControl.Set(dongle.Guid, plan.Write);
            if (err != null) { Logger.Debug("usb mode: " + err); return true; }
            _s.Revert.UsbModeLockedFor = dongle.Guid;
            SaveSettings();
            Logger.Info(Loc.T(plan.Write == UsbModeControl.Usb3 ? "usb.modeUsb3" : "usb.modeLocked"));
        }
        if (plan.RestartAdapter)
        {
            PublishBusy(Loc.T(plan.Write == UsbModeControl.Usb3 ? "usb.switchingToUsb3" : "usb.switchingToUsb2"));
            await RestartDongleAsync(dongle, ct);
            _usbWaitSince = DateTime.UtcNow;
        }
        if (plan.Target == null)
        {
            _usbWaitSince = null;
            _usbWaitLogged = null;
            return true;
        }

        var now = DateTime.UtcNow;
        _usbWaitSince ??= now;
        var ready = plan.RestartAdapter
            ? UsbReady.Wait
            : UsbModePolicy.Ready(plan.Target, link, AdapterControl.IsStarted(dongle.PnpId), AdapterControl.LastArrivalUtc(dongle.PnpId), _usbWaitSince.Value, now);
        switch (ready)
        {
            case UsbReady.Go:
                if (_usbWaitLogged != null) Logger.Ok(Loc.T(plan.Target == UsbModeControl.Usb3 ? "usb.nowUsb3" : "usb.nowUsb2"));
                _usbWaitSince = null;
                _usbWaitLogged = null;
                _usbSwitchUntil = DateTime.MinValue;
                _waitNote = null;
                return true;
            case UsbReady.GiveUp:
                // told "USB 3" and it never got there: back to USB 2.0 before the driver switches in the middle of a session
                Logger.Warn(Loc.T("usb.usb3NoSwitch"));
                Raise(NotifyKind.Warning, Loc.T("usb.modeTitle"), Loc.T("usb.usb3NoSwitch"));
                Usb3GiveUp(dongle.Guid);
                PublishBusy(Loc.T("usb.switchingToUsb2"));
                await RestartDongleAsync(dongle, ct);
                _nextRetry = DateTime.UtcNow.AddSeconds(2);
                return false;
            default:
                var note = Loc.T(plan.Target == UsbModeControl.Usb3 ? "usb.waitingUsb3" : "usb.waitingUsb2");
                if (_usbWaitLogged != plan.Target) { _usbWaitLogged = plan.Target; Logger.Info(note); }
                // the adapter leaves the bus for a few seconds when the driver switches
                if (DateTime.UtcNow.AddSeconds(15) > _usbSwitchUntil) _usbSwitchUntil = DateTime.UtcNow.AddSeconds(15);
                _waitNote = note;
                _lastError = null;
                _nextRetry = now.AddSeconds(2);
                return false;
        }
    }

    private async Task TryStartAsync(DongleInfo dongle, CancellationToken ct)
    {
        _starting = true;
        PublishBusy(Loc.T("watchdog.startingHotspot"));
        try
        {
            if (!await WaitSettledAsync(dongle, ct)) return;   // the D-Link left meanwhile: the next round deals with it
            GuardDongle(dongle);
            if (!await EnsureDriverTweaksAsync(dongle, ct)) return;   // the adapter restarts with its new settings: the next round goes on
            if (!await EnsureUsbModeAsync(dongle, ct)) return;   // switching the USB mode: the next round goes on
            if (RadarRegionToLeave(dongle))
            {
                // the adapter restarts with its own region: the next round goes on
                PublishBusy(Loc.T("radar.restoring"));
                await RestoreRegionAsync(dongle, ct);
                _nextRetry = DateTime.UtcNow.AddSeconds(2);
                return;
            }
            await PrepareDongleAsync(dongle, ct);
            if (!await WaitSettledAsync(dongle, ct)) return;
            await ScanForChannelAsync(dongle, ct);
            PublishBusy(Loc.T("watchdog.startingHotspot"));
            await _hc.StartAsync(_s, ct);
            // "Success" is not enough: with a crashed ICS service the hotspot is off again within two seconds
            if (!await StartPolicy.StaysOnAsync(_hc.StateQuiet, ms => Task.Delay(ms, ct)))
                throw new HotspotException(Loc.T("watchdog.hotspotWentOffRightAway")) { WentOff = true };
            _lastError = null;
            _waitNote = null;
            _radioOffRetries = 0;
            _notReadyRounds = 0;
            _wentOff = 0;
            if (_hc.DirectActive) _directFailures = 0;
            Logger.Ok(Loc.T("watchdog.hotspotStarted"));
            _beacon = null;
            _beaconDueAt = DateTime.UtcNow.AddSeconds(8);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            await OnStartFailedAsync(ex, dongle, ct);
        }
        finally
        {
            _starting = false;
            _busy = null;
        }
    }

    /// <summary>When the D-Link last arrived: plugged in, re-enumerated or enabled (the latest of what Windows and this app saw).</summary>
    private DateTime? DongleArrivedUtc(DongleInfo dongle)
    {
        DateTime? t = AdapterControl.LastArrivalUtc(dongle.PnpId);
        foreach (var x in new[] { _dongleSince == DateTime.MinValue ? null : _dongleSince, _dongleEnabledAt })
            if (x is DateTime v && (t == null || v > t)) t = v;
        return t;
    }

    /// <summary>
    /// Waits until the hotspot may be started (the D-Link has been there for a while, adapters were not just switched,
    /// ICS is not just starting; see <see cref="StartPolicy"/>). false = the D-Link is not there right now, nothing was started.
    /// </summary>
    private async Task<bool> WaitSettledAsync(DongleInfo dongle, CancellationToken ct)
    {
        for (int round = 0; round < 8; round++)
        {
            if (_flap.Note(AdapterControl.LastArrivalUtc(dongle.PnpId), DateTime.UtcNow, FlapNeed)) return false;   // it keeps restarting: the next round holds it
            if (!DongleRunning(dongle))
            {
                // quiet and bounded: after about a minute of "not ready" the start is tried anyway, and fails properly if it must
                if (++_notReadyRounds > 15) return true;
                if (_notReadyRounds == 1) Logger.Info(Loc.T("watchdog.dongleNotReadyWaiting"));
                _waitNote = Loc.T("watchdog.dongleNotReadyWaiting");
                _lastError = null;
                _nextRetry = DateTime.UtcNow.AddSeconds(2);
                return false;
            }
            var ics = IcsHealth.Read();
            DateTime? icsAt = ics.Running ? ics.StartedUtc : null;
            if (_icsRestartedAt is DateTime r && (icsAt == null || r > icsAt)) icsAt = r;
            double wait = ics.Pending ? 1 : StartPolicy.WaitBeforeStart(DateTime.UtcNow, DongleArrivedUtc(dongle), _wfdMovedAt, icsAt);
            if (wait <= 0) return true;
            if (round == 0 && wait >= 1) Logger.Info(Loc.T("watchdog.waitingAdapterReadyLog", Math.Ceiling(wait).ToString("0")));
            PublishBusy(Loc.T("watchdog.waitingAdapterReady"));
            // waited in slices, so that a D-Link that restarts by itself is counted here and not a minute later
            for (var until = DateTime.UtcNow.AddSeconds(Math.Min(wait, 10)); DateTime.UtcNow < until;)
            {
                await Task.Delay(TimeSpan.FromSeconds(Math.Clamp((until - DateTime.UtcNow).TotalSeconds, 0.05, 1)), ct);
                if (_flap.Note(AdapterControl.LastArrivalUtc(dongle.PnpId), DateTime.UtcNow, FlapNeed)) return false;
            }
        }
        return true;   // waited long enough: try
    }

    /// <summary>The D-Link's device exists and its driver runs (while it re-enumerates, Windows may still list the adapter).</summary>
    private static bool DongleRunning(DongleInfo dongle) =>
        string.IsNullOrEmpty(dongle.PnpId) ? DongleInfo.Find() is { IsDisabled: false } : AdapterControl.IsStarted(dongle.PnpId);

    private async Task OnStartFailedAsync(Exception ex, DongleInfo dongle, CancellationToken ct)
    {
        var he = ex as HotspotException;
        var msg = he != null ? ex.Message : Loc.T("watchdog.hotspotFailedStart") + ex.Message;
        var now = DateTime.UtcNow;

        // The D-Link disappeared while starting (re-enumerated, unplugged, reset by channel pinning):
        // wait for it to come back; nothing is wrong with the hotspot itself, so this does not count as a failed attempt.
        if (he?.DongleLost == true || !DongleRunning(dongle))
        {
            _lastError = null;
            _waitNote = Loc.T("watchdog.dongleNotReadyWaiting");
            _nextRetry = now.AddSeconds(3);
            Logger.Warn(Loc.T("watchdog.dongleLeftWhileStarting", msg));
            return;
        }
        // "Wi-Fi radio off" right after the D-Link arrived or Wi-Fi Direct was moved means "not ready yet" (2026-12-12:
        // two of these, then the hotspot came up by itself): try again quietly a few times.
        if (he?.RadioOff == true && StartPolicy.IsRadioOffTransient(now, DongleArrivedUtc(dongle), _wfdMovedAt, _radioOffRetries))
        {
            _radioOffRetries++;
            _lastError = null;
            _waitNote = Loc.T("watchdog.adapterNotReadyYet");
            _nextRetry = now.AddSeconds(5);
            Logger.Info(Loc.T("watchdog.adapterNotReadyRetry", 5));
            return;
        }

        _failures++;
        _waitNote = null;
        // "auto" on the direct access point and it does not start: Windows' own hotspot is used instead (not while
        // Windows' connection sharing is stuck: that one would not stay on at all)
        if (_hc.Engine == HotspotEngine.Direct && !_directFallback && !_directGaveUp && EnginePolicy.Normalize(_s.Engine) == EnginePolicy.Auto
            && ++_directFailures >= DirectGiveUpAfter)
        {
            _directGaveUp = true;
            _failures = 0;
            _lastError = null;
            _nextRetry = DateTime.UtcNow.AddSeconds(2);
            Logger.Error(msg);
            Logger.Warn(Loc.T("direct.gaveUp"));
            Raise(NotifyKind.Warning, Loc.T("direct.gaveUpTitle"), Loc.T("direct.gaveUp"));
            return;
        }
        if (he?.WentOff == true)
        {
            _wentOff++;
            try { await RecoverIcsAsync(ct); }
            catch (Exception e) when (e is not OperationCanceledException) { Logger.Debug("ics recovery: " + e.Message); }
        }
        int delay = Backoff(_failures);
        _nextRetry = DateTime.UtcNow.AddSeconds(delay);
        _lastError = msg;
        Logger.Error(Loc.T("watchdog.attemptRetryingS", _lastError, _failures, delay));
        if (_failures == 1 || _failures % 5 == 0) Raise(NotifyKind.Error, Loc.T("watchdog.hotspotFailedStart2"), Loc.T("watchdog.retryingAutomaticallyS", _lastError, delay));
    }

    /// <summary>
    /// The start reported success but the hotspot was off again within seconds: the ICS service (SharedAccess) has crashed
    /// or is stuck. Not running → start it now (Windows itself restarts it only after two minutes). Running, but the hotspot
    /// went off twice in a row → restart it. The next start then waits until the service has settled.
    /// </summary>
    private async Task RecoverIcsAsync(CancellationToken ct)
    {
        if (_hc.Engine == HotspotEngine.Direct) return;   // the direct access point does not involve the ICS service
        var ics = IcsHealth.Read();
        Logger.Warn(Loc.T("watchdog.icsAfterWentOff", ics.StateText));
        if (!_isAdmin || ics.Pending) return;
        if (ics.Running && _wentOff < 2) return;
        if (_icsRestartedAt is DateTime last && (DateTime.UtcNow - last).TotalSeconds < StartPolicy.IcsRestartMinSeconds) return;
        PublishBusy(Loc.T("watchdog.restartingIcs"));
        Logger.Info(Loc.T("ics.restartingIcsServiceSharedaccess"));
        if (ics.Running)
        {
            await ServiceUtil.StopReliablyAsync(IcsHealth.Service);
            await Task.Delay(1500, ct);
        }
        bool started = await ServiceUtil.StartAsync(IcsHealth.Service);
        _icsRestartedAt = DateTime.UtcNow;
        Logger.Write(started ? LogLevel.Ok : LogLevel.Warn, Loc.T(started ? "ics.icsServiceRestarted" : "ics.icsServiceIsnTRunning"));
    }

    /// <summary>
    /// The D-Link is disabled: enables it (device level included) and checks the result. Returns null when it is enabled,
    /// otherwise what to tell the user. A failed attempt is repeated after 8, 15, 30, then every 60 seconds.
    /// </summary>
    private async Task<string?> EnableDongleAsync(DongleInfo dongle, CancellationToken ct)
    {
        if (!_isAdmin) return Loc.T("watchdog.dLinkAdapterDisabledDevice");
        if (DateTime.UtcNow < _enableRetryAt) return Loc.T("watchdog.dongleEnableFailed");
        Logger.Warn(Loc.T("watchdog.dLinkAdapterDisabledEnabling"));
        PublishBusy(Loc.T("watchdog.dLinkAdapterDisabledEnabling"));
        AdapterToggleResult r;
        _flap.NoteOwnRestart(DateTime.UtcNow);
        try { r = await AdapterControl.SetEnabledAsync(dongle.Ref, true); }
        finally { _busy = null; _flap.NoteOwnRestart(DateTime.UtcNow); }
        if (r.Ok)
        {
            _enableFailures = 0;
            _enableRetryAt = DateTime.MinValue;
            _dongleEnabledAt = DateTime.UtcNow;
            Logger.Ok(Loc.T("watchdog.dongleEnabled", r.Method));
            return null;
        }
        if (r.Method == "gone") return Loc.T("watchdog.dLinkDwaF18Adapter");
        _enableFailures++;
        _enableRetryAt = DateTime.UtcNow.AddSeconds(StartPolicy.EnableRetrySeconds(_enableFailures));
        Logger.Warn(Loc.T("dongle.failedEnableDLinkAdapter") + r.Trace);
        return Loc.T("watchdog.dongleEnableFailed");
    }

    // ================================================================ 热点开错网卡

    /// <summary>
    /// 开热点前的两项自动检查（都不需要用户操作）：
    /// 1. D-Link 收信号正不正常（每次插上查一次）：比内置网卡弱很多时提示换 USB 口；
    /// 2. Windows 有没有把 Wi-Fi Direct 交给别的无线网卡：交给了别人时热点会开在那块网卡上，自动挪到 D-Link。
    /// </summary>
    private async Task PrepareDongleAsync(DongleInfo dongle, CancellationToken ct)
    {
        if (!_rxChecked)
        {
            _rxChecked = true;
            PublishBusy(Loc.T("rx.checking"));
            try { _rx = await ReceptionCheck.RunAsync(dongle, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException) { Logger.Debug("rx check: " + ex.Message); }
            if (_rx?.Compare.Weak == true) Raise(NotifyKind.Warning, Loc.T("rx.weakTitle"), _rx.Advice);
        }

        if (!_isAdmin || _wfdTried || WfdRole.DongleHasWfd(dongle)) return;
        var others = WfdRole.OtherAdapters(dongle.Mac);
        if (others.Count == 0) return;
        if (others.All(o => WfdRole.WfdPorts(o.PnpId) == 0))
        {
            // 谁都没拿到：D-Link 可能刚插上、Wi-Fi Direct 还没出来，等到插上满 20 秒
            while (!WfdRole.DongleHasWfd(dongle) && DateTime.UtcNow - (DongleArrivedUtc(dongle) ?? DateTime.MinValue) < TimeSpan.FromSeconds(20))
                await Task.Delay(1000, ct);
            if (WfdRole.DongleHasWfd(dongle)) return;
        }
        Logger.Warn(Loc.T("wfd.onOtherAdapter"));
        await MoveWfdAsync(dongle, ct);
    }

    /// <summary>把 Wi-Fi Direct 挪到 D-Link（热点必须先停掉）。失败时不再自动重试，直到 D-Link 重新插上或用户重新点“启动热点”。</summary>
    private async Task<bool> MoveWfdAsync(DongleInfo dongle, CancellationToken ct)
    {
        _wfdTried = true;
        _flap.NoteOwnRestart(DateTime.UtcNow);
        WfdMoveResult r;
        try { r = await WfdRole.MoveToDongleAsync(dongle, PublishBusy, ct); }
        finally { _flap.NoteOwnRestart(DateTime.UtcNow); }
        _wfdMovedAt = DateTime.UtcNow;   // adapters were switched off and on: the next start waits a moment
        if (r.Ok)
        {
            Logger.Ok(Loc.T("wfd.moved", r.Seconds.ToString("0")));
            return true;
        }
        // replugging does not help a D-Link that is disabled in Device Manager, so that case gets its own advice
        var why = r.DongleEnabled ? Loc.T("wfd.moveFailed") : Loc.T("watchdog.dongleEnableFailed");
        Logger.Error(why);
        Raise(NotifyKind.Warning, Loc.T("watchdog.hotspotNotDLink"), why);
        return false;
    }

    /// <summary>
    /// 热点被 Windows 开在了别的无线网卡上（例如在系统设置里开的）：停掉热点，把 Wi-Fi Direct 挪到 D-Link，再开。
    /// D-Link 已经有 Wi-Fi Direct 时只重开一次热点。每次热点开启只处理一次，不会循环。
    /// </summary>
    private async Task HandleWrongAdapterAsync(GoAdapterInfo go, DongleInfo dongle, CancellationToken ct)
    {
        Logger.Warn(Loc.T("watchdog.hotspotStartedMacNotD", go.Description, go.Mac, dongle.Mac));
        if (!_isAdmin) return;
        bool move = !WfdRole.DongleHasWfd(dongle);
        if (move && _wfdTried) return;
        _starting = true;
        try
        {
            await _hc.StopAsync(ct);
            if (move)
            {
                await MoveWfdAsync(dongle, ct);
                await Task.Delay(TimeSpan.FromSeconds(StartPolicy.SettleAfterMoveSeconds), ct);
            }
            else await Task.Delay(3000, ct);
            PublishBusy(Loc.T("watchdog.startingHotspot"));
            await _hc.StartAsync(_s, ct);
            await Task.Delay(3000, ct);
            _beacon = null;
            _beaconDueAt = DateTime.UtcNow.AddSeconds(8);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            Logger.Warn(Loc.T("watchdog.failedRestartHotspot") + ex.Message);
        }
        finally
        {
            _starting = false;
            _busy = null;
        }
        var now = NetworkInfo.FindGoAdapter(dongle.Mac);
        if (now != null && MacUtil.SameRadio(now.Mac, dongle.Mac)) Logger.Ok(Loc.T("watchdog.fixedHotspotNowDLink"));
        else Logger.Error(Loc.T("watchdog.hotspotStillNotDLink"));
    }

    /// <summary>热点网卡一直没拿到 192.168.137.x 时，临时（重启后失效）给它加上 ICS 的网关地址。</summary>
    private void AssignGoIpFallback(GoAdapterInfo go)
    {
        string scope = "192.168.137.1";
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters");
            if (k?.GetValue("ScopeAddress") is string sa && IPAddress.TryParse(sa, out _)) scope = sa;
        }
        catch { }
        Logger.Warn(Loc.T("watchdog.hotspotAdapterHasHadNo", go.Name, scope));
        var r = ProcessRunner.PowerShell(
            $"try {{ New-NetIPAddress -InterfaceIndex {go.IfIndex} -IPAddress {ProcessRunner.Q(scope)} -PrefixLength 24 -PolicyStore ActiveStore -ErrorAction Stop | Out-Null; 'OK' }} catch {{ 'ERR:' + $_.Exception.Message; exit 1 }}", 30000);
        if (r.Success) Logger.Ok(Loc.T("watchdog.assigned24HotspotAdapter", scope));
        else Logger.Warn(Loc.T("watchdog.failedSetHotspotAdapterIp") + r.Combined.Replace("ERR:", ""));
    }

    // ================================================================ 信标

    private async Task RunBeaconAsync(string goMac, string? dongleGuid, CancellationToken ct)
    {
        if (_beaconRunning) return;
        _beaconRunning = true;
        try
        {
            var (res, reason) = await BeaconChecker.CheckAsync(goMac, dongleGuid, ct, ChannelInfo.KnownGoChannel);
            _beacon = res;
            _beaconNote = reason;
            _beaconMisses = res != null ? 0 : _beaconMisses + 1;
            if (res != null)
            {
                Logger.Write(res.Info.IsFull ? LogLevel.Ok : LogLevel.Warn,
                    Loc.T("watchdog.beaconCheck", res.ScannerName, res.Summary) + (res.Info.IsFull ? Loc.T("watchdog.fullSpeed") : Loc.T("watchdog.notFullSpeed")));
                if (res.Radio is { Any: true } radio) Logger.Debug("beacon: " + radio.Text);
                if (res.SameChannelOthers.Count > 0)
                    Logger.Info(Loc.T("watchdog.otherWiFiNetworksSame", res.SameChannelOthers.Count, string.Join(", ", res.SameChannelOthers.Take(6))));
            }
            else if (reason != null) Logger.Info(Loc.T("watchdog.beaconCheck2") + reason);
        }
        catch (Exception ex) { _beaconNote = Loc.T("watchdog.beaconCheckFailed") + ex.Message; }
        finally { _beaconRunning = false; }
        Wake();
    }

    public async Task CheckBeaconNowAsync()
    {
        var st = Status;
        if (st.Go == null || st.Hotspot?.State != HotspotState.On)
        {
            Logger.Warn(Loc.T("watchdog.hotspotIsnTRunningSo"));
            return;
        }
        await RunBeaconAsync(st.Go.Mac, st.Dongle?.Guid, CancellationToken.None);
    }

    // ================================================================ 设备

    private void OnLeaseChanged(LeaseEvent e)
    {
        var name = e.Lease.HostName ?? e.Lease.Mac;
        switch (e.Kind)
        {
            case LeaseEventKind.Granted:
                Logger.Ok(Loc.T("watchdog.deviceGotIp", name, e.Lease.Mac, e.Lease.Ip));
                break;
            case LeaseEventKind.Released:
                Logger.Info(Loc.T("watchdog.deviceReleasedIp", name, e.Lease.Ip));
                break;
            case LeaseEventKind.Declined:
                Logger.Warn(Loc.T("watchdog.deviceReportedAddressConflict", name, e.Lease.Ip));
                break;
        }
        Wake();
    }

    private List<ClientRow> UpdateClients(HotspotSnapshot snap, GoAdapterInfo? go, DateTime now)
    {
        var leases = _dhcp.Leases.All().ToDictionary(l => MacUtil.Format(l.Mac), StringComparer.OrdinalIgnoreCase);
        var arp = new Dictionary<string, IPAddress>(StringComparer.OrdinalIgnoreCase);
        if (go != null)
        {
            foreach (var a in IpHelper.GetArpTable())
            {
                if (a.InterfaceIndex != go.IfIndex || (a.Type != 3 && a.Type != 4)) continue;
                var b = a.Address.GetAddressBytes();
                if (b[0] >= 224 || b[3] == 255) continue;
                arp[MacUtil.Format(a.Mac)] = a.Address;
            }
        }

        var online = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in snap.Clients)
        {
            var mac = MacUtil.Format(c.Mac);
            if (string.IsNullOrEmpty(mac)) continue;
            online.Add(mac);
            if (!_clients.TryGetValue(mac, out var st)) _clients[mac] = st = new ClientState { FirstSeen = now };
            if (!st.Online) { st.Online = true; st.FirstSeen = now; st.JoinNotified = false; }
            st.LastSeen = now;
            st.HostNames = c.HostNames.Where(h => !IPAddress.TryParse(h, out _)).ToList();
        }

        string? IpOf(string mac)
        {
            if (leases.TryGetValue(mac, out var l) && l.IsActive(now)) return l.Ip;
            return arp.TryGetValue(mac, out var ip) ? ip.ToString() : null;
        }
        string NameOf(string mac)
        {
            if (leases.TryGetValue(mac, out var l) && !string.IsNullOrEmpty(l.HostName)) return l.HostName!;
            if (_clients.TryGetValue(mac, out var st) && st.HostNames.Count > 0) return st.HostNames[0];
            return mac;
        }

        foreach (var (mac, st) in _clients.ToList())
        {
            if (st.Online && !online.Contains(mac))
            {
                st.Online = false;
                if (st.JoinNotified)
                {
                    Logger.Info(Loc.T("watchdog.deviceDisconnected", NameOf(mac), mac));
                    Raise(NotifyKind.Info, Loc.T("watchdog.deviceDisconnected2"), NameOf(mac));
                }
            }
            else if (st.Online && !st.JoinNotified)
            {
                var ip = IpOf(mac);
                if (ip != null || now - st.FirstSeen > TimeSpan.FromSeconds(8))
                {
                    st.JoinNotified = true;
                    var text = ip != null ? $"{NameOf(mac)}  IP {ip}" : Loc.T("watchdog.noIpYet", NameOf(mac));
                    Logger.Write(ip != null && !ip.StartsWith("169.254.") ? LogLevel.Ok : LogLevel.Warn, Loc.T("watchdog.deviceConnected", text, mac));
                    Raise(NotifyKind.Info, Loc.T("watchdog.deviceConnected2"), text);
                }
            }
            if (!st.Online && now - st.LastSeen > TimeSpan.FromHours(2)) _clients.Remove(mac);
        }

        var rows = new List<ClientRow>();
        foreach (var mac in online)
        {
            leases.TryGetValue(mac, out var l);
            rows.Add(new ClientRow(mac, IpOf(mac), NameOf(mac) == mac ? null : NameOf(mac), DateTime.Now, true, l?.VendorClass));
        }
        foreach (var l in leases.Values.Where(l => !online.Contains(MacUtil.Format(l.Mac)) && now - l.LastSeen < TimeSpan.FromHours(2)))
        {
            var mac = MacUtil.Format(l.Mac);
            rows.Add(new ClientRow(mac, l.IsActive(now) ? l.Ip : null, l.HostName, l.LastSeen.ToLocalTime(), false, l.VendorClass));
        }
        return rows;
    }

    private List<string> BuildHints(HotspotSnapshot snap, GoAdapterInfo? go, bool? goOnDongle, DhcpStatus dhcp, NatStatus nat, List<ClientRow> rows, DateTime now)
    {
        var hints = new List<string>();
        var av = Loc.T("watchdog.ifYouUseSecuritySoftware");
        if (!_isAdmin)
            hints.Add(Loc.T("watchdog.notRunningAsAdministratorBuilt"));
        if (_vpn.Count > 0)
            hints.Add(Loc.T("vpn.hint", VpnDetector.Names(_vpn)));
        if (_sharingLeft is { } left && snap.State != HotspotState.On)
            hints.Add(Loc.T("sharing.hint", left.Text()));
        if (goOnDongle == false)
            hints.Add(Loc.T("watchdog.hotspotRunningNotDLink", go?.Description));
        if (snap.State == HotspotState.On && _hc.DirectActive && _directFallback)
            hints.Add(Loc.T("direct.hintFallback"));
        if (snap.State == HotspotState.On && !_hc.DirectActive && _directGaveUp && EnginePolicy.Normalize(_s.Engine) == EnginePolicy.Auto)
            hints.Add(Loc.T("direct.gaveUp"));
        if (snap.State == HotspotState.On && _hc.DirectActive && !DirectApFormat.AuthSupported(_s.Auth))
            hints.Add(Loc.T("direct.wpa2Only"));
        if (_rx?.Compare.Weak == true)
            hints.Add(_rx.Hint);
        if (snap.CapabilityProblem != null && snap.State != HotspotState.On)
            hints.Add(Loc.T("watchdog.systemReports") + snap.CapabilityProblem);

        if (dhcp.Provider == DhcpProvider.Ours)
        {
            foreach (var mac in _dhcp.StuckClients())
            {
                hints.Add(Loc.T("watchdog.deviceKeepsRequestingIpApp", mac, av));
                NotifyHintOnce("stuck:" + mac, NotifyKind.Warning, Loc.T("watchdog.deviceCanTGetIp"), Loc.T("watchdog.ipAddressesSentByApp"));
            }
            var traces = _dhcp.Traces();
            foreach (var r in rows.Where(r => r.Online && r.Ip == null))
            {
                if (_clients.TryGetValue(r.Mac, out var st) && now - st.FirstSeen > TimeSpan.FromSeconds(25) && !traces.ContainsKey(r.Mac.Replace(":", "-")))
                {
                    hints.Add(Loc.T("watchdog.deviceConnectedHotspotButApp", r.HostName ?? r.Mac, av));
                    NotifyHintOnce("noreq:" + r.Mac, NotifyKind.Warning, Loc.T("watchdog.noIpRequestsFromDevices"), Loc.T("watchdog.windowsFirewallOrKasperskyBlocking"));
                }
            }
        }
        foreach (var r in rows.Where(r => r.Online && r.Ip != null && r.Ip.StartsWith("169.254.")))
            hints.Add(Loc.T("watchdog.deviceUsingSelfAssigned169", r.HostName ?? r.Mac));
        if (dhcp.Provider == DhcpProvider.Error && _isAdmin)
            hints.Add(Loc.T("watchdog.builtDhcpIsnTRunning") + dhcp.Text);
        if (_driver.Kind == DriverStateKind.PresentNoDriver)
            hints.Add(DriverStrings.InlineWarning);
        if (snap.State == HotspotState.On && go != null && go.HasUsableIp && !nat.Ok && nat.Provider is not (NatProvider.Disabled or NatProvider.LanOnly))
            hints.Add(Loc.T("watchdog.devicesCanConnectHotspotBut") + nat.Text);
        if (!_s.Internet.Allow && snap.State == HotspotState.On && dhcp.Provider == DhcpProvider.Ics)
            hints.Add(InternetStrings.IcsHint);
        if (_beacon != null && !_beacon.Info.IsFull)
            hints.Add(Loc.T("watchdog.beaconShowsHotspotIsnT", _beacon.Summary));
        return hints;
    }

    /// <summary>The devices the join monitor knows (joining, connected, failed), most recent first.</summary>
    public IReadOnlyList<ClientJoinRecord> JoinRecords => _joins.Snapshot();

    /// <summary>The join monitor's recent findings (oldest first), for the diagnostics report.</summary>
    public IReadOnlyList<JoinFinding> JoinHistory => _joins.History();

    /// <summary>Why the WLAN event monitor is not running (null = running or not started yet).</summary>
    public string? JoinMonitorError => _joinMonitor?.Error;

    private void TrackJoins(HotspotSnapshot snap, GoAdapterInfo? go, DhcpStatus dhcp, bool on, DateTime now)
    {
        if (on && go != null)
        {
            _joinFilter.Add(go.Id, go.Mac);
            if (!_joinMonitorTried)
            {
                _joinMonitorTried = true;
                var m = new ClientJoinMonitor(_joins, _joinFilter);
                // backlog: what happened since the hotspot came up (at most 15 minutes), so joins made while the app started are explained too
                var since = new[] { now - TimeSpan.FromMinutes(15), (_onSince ?? now) - TimeSpan.FromMinutes(1) }.Max();
                if (m.Start(since)) { _joinMonitor = m; Logger.Debug(Loc.T("join.monitorOn")); }
                else { Logger.Debug(Loc.T("join.monitorUnavailable", m.Error ?? "?")); m.Dispose(); }
            }
        }
        if (_joinWasOn && !on) _joins.HotspotStopped(now);
        _joinWasOn = on;

        var ctx = new JoinContext
        {
            Dhcp = dhcp.Provider switch { DhcpProvider.Ours => JoinDhcp.Ours, DhcpProvider.Ics => JoinDhcp.Ics, _ => JoinDhcp.Other },
            Wpa3 = _s.Auth.Contains("WPA3", StringComparison.OrdinalIgnoreCase),
        };
        foreach (var l in _dhcp.Leases.All()) ctx.AddLease(l.Mac, l.Ip, l.HostName, l.LastSeen, l.IsActive(now));
        foreach (var (mac, t) in _dhcp.Traces()) ctx.AddDhcpPacket(mac, t.LastPacket);
        if (go != null) foreach (var n in IpHelper.GetNeighbors(go.IfIndex)) ctx.AddNeighbor(n);
        if (on)
        {
            ctx.Present = new HashSet<string>(StringComparer.Ordinal);
            foreach (var c in snap.Clients) ctx.AddPresent(c.Mac, c.HostNames.FirstOrDefault(h => !IPAddress.TryParse(h, out _)));
        }
        ReportJoins(_joins.Tick(now, ctx));
    }

    /// <summary>Logs every finding; notifies only for live failures the other hints do not already cover.</summary>
    private void ReportJoins(List<JoinFinding> found)
    {
        foreach (var f in found)
        {
            var msg = f.Message;
            if (f.IsSuccess) { Logger.Debug(msg); continue; }
            Logger.Warn(msg);
            if (f.FromBacklog) continue;
            bool toast = f.Failure switch
            {
                JoinFailure.WrongPassword or JoinFailure.DroppedAfterAuth or JoinFailure.ReconnectLoop => true,
                // this app's DHCP: the "no IP requests" hint already notifies
                JoinFailure.NoIp => f.Dhcp != JoinDhcp.Ours,
                _ => false,
            };
            if (toast) Raise(NotifyKind.Warning, JoinText.Title(f), msg);
        }
    }

    private void NotifyHintOnce(string key, NotifyKind kind, string title, string text)
    {
        if (!NotifyDue(key)) return;
        Logger.Warn(title + Loc.T("common.colon") + text);
        Raise(kind, title, text);
    }

    /// <summary>At most one notification per key every 10 minutes.</summary>
    private bool NotifyDue(string key)
    {
        if (_hintNotified.TryGetValue(key, out var t) && DateTime.UtcNow - t < TimeSpan.FromMinutes(10)) return false;
        _hintNotified[key] = DateTime.UtcNow;
        return true;
    }

    // ================================================================ VPN / sharing

    /// <summary>
    /// While the hotspot is wanted or on: finds connected VPNs, logs each one when it appears and notifies (not for the ones
    /// the user already accepted in the start dialog; at most every 10 minutes per adapter).
    /// </summary>
    private void TrackVpn(bool active)
    {
        if (!active)
        {
            if (_vpn.Count > 0) _vpn = new List<VpnAdapter>();
            _vpnSeen.Clear();
            return;
        }
        var found = VpnDetector.Detect();
        _vpn = found;
        foreach (var v in found)
        {
            if (!_vpnSeen.Add(v.Name)) continue;
            Logger.Warn(Loc.T("vpn.logDetected", v.Display, v.Marker));
            bool accepted;
            lock (_vpnAccepted) accepted = _vpnAccepted.Contains(v.Name);
            if (!accepted && NotifyDue("vpn:" + v.Name))
                Raise(NotifyKind.Warning, Loc.T("vpn.title"), Loc.T("vpn.notify", v.Name));
        }
        foreach (var gone in _vpnSeen.Where(n => !found.Any(v => v.Name.Equals(n, StringComparison.OrdinalIgnoreCase))).ToList())
        {
            _vpnSeen.Remove(gone);
            Logger.Info(Loc.T("vpn.logGone", gone));
        }
    }

    /// <summary>
    /// The hotspot is off: this app's WinNAT and the IPv4 forwarding it switched on (also on the uplink adapter) are
    /// taken back. Needs administrator rights. A few tries, half a minute apart, then it is left to "Revert".
    /// </summary>
    private void ReleaseNat(DateTime now)
    {
        if (!_isAdmin || _natReleaseTries >= 3 || now < _natReleaseAt || !_nat.HoldsChanges) return;
        _natReleaseTries++;
        _natReleaseAt = now.AddSeconds(30);
        try { _nat.Release(); }
        catch (Exception ex) { Logger.Debug("nat release: " + ex.Message); }
    }

    /// <summary>After a stop (in the background): waits up to 15 s for Windows to turn ICS sharing and IPv4 forwarding off, then logs / notifies.</summary>
    private void StartSharingCheck()
    {
        int gen = Interlocked.Increment(ref _sharingGen);
        _ = Task.Run(async () =>
        {
            try
            {
                var rep = await SharingCheck.WaitUntilCleanAsync(() => SharingCheck.Check(_s), TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(2.5),
                    () => DesiredOn || gen != Volatile.Read(ref _sharingGen));
                if (rep != null) ReportSharing(rep, Loc.T("sharing.afterStop"), notify: true);
            }
            catch (Exception ex) { Logger.Debug("sharing check: " + ex.Message); }
        });
    }

    private void ReportSharing(SharingReport rep, string logPrefix, bool notify)
    {
        if (rep.Clean)
        {
            _sharingLeft = null;
            Logger.Ok(logPrefix + rep.OkLine());
            return;
        }
        _sharingRecheckAt = DateTime.UtcNow.AddSeconds(30);
        _sharingLeft = rep;
        foreach (var line in rep.ProblemLines().Concat(rep.AdviceLines())) Logger.Warn(logPrefix + line);
        if (notify) Raise(NotifyKind.Warning, Loc.T("sharing.title"), rep.Text());
        Wake();
    }

    /// <summary>Something was left on after the last stop: look again every 30 s (hint until it is gone or the hotspot is back on).</summary>
    private void RecheckSharing(bool on, DateTime now)
    {
        if (_sharingLeft == null) return;
        if (on || DesiredOn) { _sharingLeft = null; return; }
        if (now < _sharingRecheckAt) return;
        _sharingRecheckAt = now.AddSeconds(30);
        var rep = SharingCheck.Check(_s);
        if (!rep.Clean) { _sharingLeft = rep; return; }
        _sharingLeft = null;
        Logger.Ok(Loc.T("sharing.recovered", rep.OkLine()));
    }

    // ================================================================ 状态发布

    private void Publish(HotspotSnapshot snap, DongleInfo? dongle, GoAdapterInfo? go, bool? goOnDongle, DhcpStatus dhcp, NatStatus nat,
        UplinkInfo? uplink, List<ClientRow> rows, List<string> hints)
    {
        bool on = snap.State == HotspotState.On;
        OverallState state;
        string detail;
        int? retryIn = null;
        if (_starting) { state = OverallState.Starting; detail = Loc.T("watchdog.startingHotspot2"); }
        else if (on)
        {
            state = OverallState.Running;
            int n = rows.Count(r => r.Online);
            detail = Loc.T("watchdog.nameDevicesConnected", snap.Ssid, snap.BandText ?? "?", n, InternetStrings.StatusText(_s.Internet.Allow))
                + (_hc.DirectActive ? Loc.T("direct.suffix") : "") + (DesiredOn ? "" : Loc.T("watchdog.notStartedByApp"));
        }
        else if (_flapHold) { state = OverallState.Error; detail = Loc.T(_flapKey); }
        else if (DesiredOn && _icsNat.Stuck && (EnginePolicy.Choose(_s.Engine, true, DirectSuits()) != HotspotEngine.Direct || !DirectAp.Available)) { state = OverallState.Error; detail = StuckText(); }
        else if (!DesiredOn) { state = OverallState.Stopped; detail = Loc.T("watchdog.clickStartHotspotTurnIt"); }
        else if (_waitNote != null && (dongle != null ? !dongle.IsDisabled : UsbSwitching)) { state = OverallState.Starting; detail = _waitNote; }
        else if (_failures > 0 && dongle != null && !dongle.IsDisabled)
        {
            state = OverallState.Retrying;
            retryIn = Math.Max(0, (int)Math.Ceiling((_nextRetry - DateTime.UtcNow).TotalSeconds));
            detail = Loc.T("watchdog.startAttemptFailedRetryingS", _failures, retryIn, _lastError);
        }
        else if (_lastError != null || snap.State is HotspotState.NoUplink or HotspotState.Error)
        {
            state = OverallState.Error;
            detail = _lastError ?? snap.Error ?? Loc.T("watchdog.hotspotUnavailable");
        }
        else { state = OverallState.Starting; detail = HotspotController.StateText(snap.State); }

        var st = new AppStatus
        {
            State = state,
            Headline = AppStatus.HeadlineFor(state),
            Detail = detail,
            BusyText = _busy,
            DesiredOn = DesiredOn,
            IsAdmin = _isAdmin,
            Hotspot = snap,
            Dongle = dongle,
            Go = go,
            GoOnDongle = goOnDongle,
            Beacon = _beacon,
            BeaconNote = _beaconNote,
            BeaconRunning = _beaconRunning,
            Dhcp = dhcp,
            Nat = nat,
            UplinkName = uplink != null ? Loc.T("common.nameParen", snap.UplinkName, uplink.Name) : snap.UplinkName,
            Clients = rows,
            Joins = _joins.Snapshot(),
            Hints = hints,
            RetryInSeconds = retryIn,
            Driver = _driver,
            Channel = ChannelInfo.Last,
            Pin = _pin.Status,
            InternetAllowed = _s.Internet.Allow,
            RxWeak = _rx?.Compare.Weak == true,
            Usb3Wanted = _s.Usb3,
            Usb = dongle == null ? null : UsbModeControl.Link(dongle.PnpId),
            Direct = on && _hc.DirectActive,
            DirectFallback = on && _hc.DirectActive && _directFallback,
            Engine = EnginePolicy.Normalize(_s.Engine),
        };
        lock (_statusLock) _status = st;
        try { StatusChanged?.Invoke(st); } catch { }
    }

    private void PublishBusy(string text)
    {
        _busy = text;
        AppStatus cur;
        lock (_statusLock)
        {
            var o = _status;
            cur = new AppStatus
            {
                State = OverallState.Starting, Headline = o.Headline, Detail = o.Detail, BusyText = text, DesiredOn = DesiredOn, IsAdmin = _isAdmin,
                Hotspot = o.Hotspot, Dongle = o.Dongle, Go = o.Go, GoOnDongle = o.GoOnDongle, Beacon = o.Beacon, BeaconNote = o.BeaconNote,
                BeaconRunning = o.BeaconRunning, Dhcp = o.Dhcp, Nat = o.Nat, UplinkName = o.UplinkName, Clients = o.Clients, Joins = o.Joins, Hints = o.Hints,
                RetryInSeconds = o.RetryInSeconds, Driver = _driver, Channel = ChannelInfo.Last, Pin = _pin.Status, InternetAllowed = _s.Internet.Allow,
                RxWeak = o.RxWeak, Usb3Wanted = _s.Usb3, Usb = o.Usb, Direct = o.Direct, DirectFallback = o.DirectFallback, Engine = o.Engine,
            };
            _status = cur;
        }
        try { StatusChanged?.Invoke(cur); } catch { }
    }

    private void Raise(NotifyKind kind, string title, string text)
    {
        try { Notify?.Invoke(new Notification(kind, title, text)); } catch { }
    }

    // ================================================================ 用户操作

    private async Task<T> RunOpAsync<T>(string busy, Func<Task<T>> body)
    {
        await _op.WaitAsync();
        try
        {
            PublishBusy(busy);
            _flap.NoteOwnRestart(DateTime.UtcNow);   // repairs, driver installs and debug commands restart adapters themselves
            return await body();
        }
        finally
        {
            _flap.NoteOwnRestart(DateTime.UtcNow);
            _busy = null;
            _op.Release();
            Wake();
        }
    }

    /// <summary>Internal state for the debug agent and the diagnostics.</summary>
    public sealed record DebugInfo(int Failures, double RetryInSeconds, string? LastError, bool Starting, string? Busy, bool WfdTried,
        DateTime? DongleArrivedUtc, DateTime? WfdMovedUtc, DateTime? IcsRestartedUtc, int RadioOffRetries, int WentOff, int EnableFailures);

    public DebugInfo Debug
    {
        get
        {
            var d = Status.Dongle;
            return new DebugInfo(_failures, Math.Max(0, (_nextRetry - DateTime.UtcNow).TotalSeconds), _lastError, _starting, _busy, _wfdTried,
                d == null ? null : DongleArrivedUtc(d), _wfdMovedAt, _icsRestartedAt, _radioOffRetries, _wentOff, _enableFailures);
        }
    }

    /// <summary>Debug agent: runs something while the watchdog is held (one operation at a time, like every user action).</summary>
    public Task<T> RunExclusiveAsync<T>(string busy, Func<Task<T>> body) => RunOpAsync(busy, body);

    /// <summary>Debug agent: marks that adapters were just switched / ICS just restarted, so the next start waits.</summary>
    public void NoteDisturbance(bool wfdMoved = false, bool icsRestarted = false)
    {
        if (wfdMoved) _wfdMovedAt = DateTime.UtcNow;
        if (icsRestarted) _icsRestartedAt = DateTime.UtcNow;
    }

    /// <summary>acceptedVpn = VPN adapters the user was warned about in the start dialog and chose to start anyway.</summary>
    public async Task StartHotspotAsync(IEnumerable<string>? acceptedVpn = null)
    {
        lock (_vpnAccepted)
        {
            _vpnAccepted.Clear();
            if (acceptedVpn != null) _vpnAccepted.UnionWith(acceptedVpn);
        }
        // 用户重新点“启动热点”：允许再自动挪一次 Wi-Fi Direct
        if (!DesiredOn) _wfdTried = false;
        DesiredOn = true;
        _failures = 0;
        _nextRetry = DateTime.MinValue;
        _lastError = null;
        _lastDongleProblem = null;
        _waitNote = null;
        _radioOffRetries = 0;
        _notReadyRounds = 0;
        _wentOff = 0;
        _enableFailures = 0;
        _enableRetryAt = DateTime.MinValue;
        // held because it kept restarting: the user wants another try (it is switched back on by the next round)
        _flapHold = false;
        _flapDisabled = false;
        _flapAway = false;
        _flap.Reset();
        _guardDone = false;
        _directFallbackSaid = false;
        _directFailures = 0;
        _directGaveUp = false;
        Logger.Info(Loc.T("watchdog.userClickedStartHotspot"));
        Wake();
        await Task.CompletedTask;
    }

    public Task StopHotspotAsync() => RunOpAsync(Loc.T("watchdog.stoppingHotspot"), async () =>
    {
        DesiredOn = false;
        lock (_vpnAccepted) _vpnAccepted.Clear();
        Logger.Info(Loc.T("watchdog.userClickedStopHotspotWatchdog"));
        _dhcp.StopServer(Loc.T("watchdog.stoppedByUser"));
        try { await _hc.StopAsync(); }
        catch (Exception ex) { Logger.Error(Loc.T("watchdog.failedStopHotspot") + ex.Message); }
        try { await RestoreRegionAsync(null, CancellationToken.None); }
        catch (Exception ex) { Logger.Debug("radar region: " + ex.Message); }
        return true;
    });

    /// <summary>
    /// 保存并应用热点名/密码/频段/加密。返回错误说明，成功返回 null。
    /// engine / directChannel (null = unchanged): what starts the hotspot (auto | windows | direct) and the direct access
    /// point's channel (0 = the driver's choice). A running hotspot is restarted when anything it runs with changed.
    /// </summary>
    public Task<string?> ApplyHotspotSettingsAsync(string ssid, string password, string band, string auth, string? engine = null, int? directChannel = null) =>
        RunOpAsync<string?>(Loc.T("watchdog.applyingHotspotSettings"), async () =>
    {
        var err = AppSettings.Validate(ssid, password);
        if (err != null) return err;
        var oldPw = _s.Password;
        var before = (_s.Ssid, _s.Password, _s.Band, _s.Auth, EnginePolicy.Normalize(_s.Engine), _s.Channel.Direct);
        _s.Ssid = ssid.Trim();
        _s.Password = password;
        _s.Band = band;
        _s.Auth = auth;
        if (engine != null) _s.Engine = EnginePolicy.Normalize(engine);
        _directFailures = 0;
        _directGaveUp = false;
        // kept also while 2.4 GHz is chosen (it is simply not used there): the choice is back when 5 GHz is
        _s.Channel.Direct = DirectApFormat.ChannelSetting(directChannel ?? _s.Channel.Direct);
        Logger.RegisterSecret(password);
        if (oldPw != password) Logger.ForgetSecret(oldPw);
        bool saved = before != (_s.Ssid, _s.Password, _s.Band, _s.Auth, EnginePolicy.Normalize(_s.Engine), _s.Channel.Direct);
        SaveSettings();
        if (before.Item5 != EnginePolicy.Normalize(_s.Engine) || before.Item6 != _s.Channel.Direct)
            Logger.Info(Loc.T("direct.engineSet", EngineStrings.Name(_s.Engine), EngineStrings.ChannelName(_s.Channel.Direct)));
        try
        {
            bool changed = await LeaveOtherEngineAsync();
            if (changed && _hc.Engine == HotspotEngine.Windows)
            {
                // Windows' hotspot is started by the watchdog's own round: it looks at Windows' sharing first (a start
                // with the sharing driver stuck is switched off again a second later) and waits for the adapter to settle
                _nextRetry = DateTime.MinValue;
                Wake();
                return null;
            }
            if (!changed) changed = await _hc.ApplyConfigAsync(_s);
            if (!changed)
            {
                if (!saved) Logger.Info(Loc.T("watchdog.hotspotSettingsUnchanged"));
                else if (!DesiredOn) Logger.Info(Loc.T("direct.savedForNextStart"));
                if (saved) { _nextRetry = DateTime.MinValue; Wake(); }
                return null;
            }
            if (!_hc.DirectActive && _hc.Engine != HotspotEngine.Direct) Logger.Ok(Loc.T("watchdog.hotspotSettingsSavedWindowsMobile"));
            // Windows' hotspot with its sharing driver stuck would be switched off again a second later: the next round says so instead
            if (DesiredOn && _hc.Engine == HotspotEngine.Windows && _icsNat.Stuck)
            {
                _nextRetry = DateTime.MinValue;
                Wake();
                return null;
            }
            if (DesiredOn && RadarRegionToLeave())
            {
                // off the radar channels: the adapter restarts with its own region first, in the watchdog's own round
                _dhcp.StopServer(Loc.T("direct.applying"));
                _lastState = HotspotState.Off;   // stopped on purpose: not "stopped unexpectedly"
                _onSince = null;
                _beacon = null;
                _beaconNote = null;
                _nextRetry = DateTime.MinValue;
                Wake();
                return null;
            }
            if (DesiredOn)
            {
                await _hc.StartAsync(_s);
                _beacon = null;
                _beaconDueAt = DateTime.UtcNow.AddSeconds(8);
                Logger.Ok(Loc.T("watchdog.hotspotRestartedWithNewSettings"));
            }
            return null;
        }
        catch (Exception ex)
        {
            Logger.Error(Loc.T("watchdog.failedApplyHotspotSettings") + ex.Message);
            _nextRetry = DateTime.MinValue;
            Wake();
            return ex.Message;
        }
    });

    /// <summary>
    /// What is said when Windows' hotspot cannot be used because the sharing driver is stuck. With the engine set to
    /// "Windows Mobile hotspot" by hand there is a way out that needs no restart, so it is named.
    /// </summary>
    private static string StuckText() =>
        Loc.T("ics.natDriverStuck") + (DirectAp.Available ? Loc.T("ics.natDriverStuckTryDirect") : "");

    /// <summary>Setting "auto" may use the direct access point (see <see cref="EnginePolicy.DirectSuits"/>).</summary>
    private bool DirectSuits() => EnginePolicy.DirectSuits(DirectAp.Available, _s.Auth, _s.KeepHotspotOnClose, _directGaveUp);

    /// <summary>The engine a start would use right now (the direct one also while Windows' sharing driver is stuck).</summary>
    private HotspotEngine WantedEngine()
    {
        var e = EnginePolicy.Choose(_s.Engine, _icsNat.Stuck, DirectSuits());
        return e == HotspotEngine.Direct && !DirectAp.Available ? HotspotEngine.Windows : e;
    }

    /// <summary>
    /// The hotspot this app keeps on runs on the other engine than the settings ask for now: stops it and switches.
    /// Returns whether it did (the caller starts the hotspot again).
    /// </summary>
    private async Task<bool> LeaveOtherEngineAsync()
    {
        var want = WantedEngine();
        // "fallback" = direct only because Windows' sharing is stuck; kept right also when the setting alone changed
        bool fallback = want == HotspotEngine.Direct && EnginePolicy.Choose(_s.Engine, false, DirectSuits()) == HotspotEngine.Windows;
        if (!DesiredOn || _hc.StateQuiet() != HotspotState.On)
        {
            _hc.Engine = want;
            _directFallback = fallback;
            return false;
        }
        if ((want == HotspotEngine.Direct) == _hc.DirectActive)
        {
            _directFallback = fallback;
            return false;
        }
        Logger.Info(Loc.T("direct.switching", EngineStrings.Name(want == HotspotEngine.Direct ? EnginePolicy.Direct : EnginePolicy.Windows)));
        _dhcp.StopServer(Loc.T("direct.applying"));
        await _hc.StopAsync();
        // stopped on purpose: the next round must not report "the hotspot stopped unexpectedly"
        _lastState = HotspotState.Off;
        _onSince = null;
        _beacon = null;
        _beaconNote = null;
        await Task.Delay(1500);
        _hc.Engine = want;
        _directFallback = fallback;
        return true;
    }

    /// <summary>The engine and direct channel alone (the other hotspot settings stay as they are).</summary>
    public Task<string?> SetEngineAsync(string engine, int? directChannel = null) =>
        ApplyHotspotSettingsAsync(_s.Ssid, _s.Password, _s.Band, _s.Auth, engine, directChannel);

    /// <summary>Test builds only: the direct access point uses this name and passphrase instead of the settings (null = the settings again).</summary>
    public void SetDirectOverride((string Ssid, string Passphrase)? o) => _hc.DirectOverride = o;

    /// <summary>Test builds only: every start of the direct access point fails from now on (false = works again).</summary>
    public void SetDirectFails(bool fails) => _hc.DirectFailsForTest = fails;

    /// <summary>
    /// 允许 / 禁止连接的设备访问互联网（internet.allow），立即生效，不重开热点：
    /// 关 = 删除本软件的 NAT、关闭热点网卡的转发、DHCP 不再下发 DNS；开 = 恢复 NAT 和转发。返回给用户看的结果。
    /// </summary>
    public Task<(bool Ok, string Message)> SetInternetAllowedAsync(bool allow) => RunOpAsync(allow ? Loc.T("watchdog.allowingInternetAccess") : Loc.T("watchdog.switchingLanOnly"), async () =>
    {
        bool changed = _s.Internet.Allow != allow;
        _s.Internet.Allow = allow;
        SaveSettings();
        _nat.Invalidate();
        if (changed) Logger.Info(Loc.T("watchdog.setting") + InternetStrings.StatusText(allow));
        await Task.CompletedTask;
        var snap = _hc.GetSnapshot();
        bool on = snap.State == HotspotState.On;
        if (!on)
        {
            // 热点没开：仅局域网时也顺手删掉本软件的 NAT
            if (!allow)
            {
                var st0 = _nat.Reconcile(null, null, false, _isAdmin);
                if (!st0.Ok) return (false, InternetStrings.StatusText(allow) + Loc.T("common.period") + st0.Text);
            }
            return (true, InternetStrings.StatusText(allow) + Loc.T("common.period") + InternetStrings.SavedOnlyNotRunning);
        }
        var dongle = DongleInfo.Find();
        var go = NetworkInfo.FindGoAdapter(dongle?.Mac);
        var uplink = NetworkInfo.GetUplink(snap.UplinkAdapterId);
        var dhcpSt = _dhcp.Reconcile(go, uplink, on, _isAdmin, on && _hc.DirectActive);
        var natSt = go != null || !allow
            ? _nat.Reconcile(go, uplink, dhcpSt.Provider == DhcpProvider.Ics, _isAdmin)
            : new NatStatus(NatProvider.None, Loc.T("watchdog.hotspotAdapterIsnTReady"), false);
        Logger.Write(natSt.Ok ? LogLevel.Ok : LogLevel.Warn, "NAT: " + natSt.Text);
        var msg = allow ? InternetStrings.AppliedOn : InternetStrings.AppliedOff;
        bool ok = natSt.Ok;
        if (!natSt.Ok) msg += "\n" + natSt.Text;
        if (!allow && dhcpSt.Provider == DhcpProvider.Ics && natSt.Ok) { msg += "\n" + InternetStrings.IcsHint; ok = false; }
        return (ok, msg);
    });

    /// <summary>
    /// The "USB 3 mode" setting. The adapter restarts when its USB mode changes, so a running hotspot is stopped properly
    /// first (never cut off: that is what can leave Windows' sharing driver stuck); the watchdog starts it again afterwards.
    /// </summary>
    public Task<(bool Ok, string Message)> SetUsb3Async(bool usb3) => RunOpAsync(Loc.T(usb3 ? "usb.switchingToUsb3" : "usb.switchingToUsb2"), async () =>
    {
        if (!_isAdmin) return (false, Loc.T("usb.needAdmin"));
        bool changed = _s.Usb3 != usb3;
        _s.Usb3 = usb3;
        SaveSettings();
        _usbNote = null;
        _usbWaitSince = null;
        _usbWaitLogged = null;
        if (changed) Logger.Info(Loc.T(usb3 ? "usb.settingOn" : "usb.settingOff"));
        var dongle = DongleInfo.Find();
        if (dongle == null || dongle.IsDisabled || UsbModeControl.Read(dongle.Guid) is not UsbModeState st) return (true, Loc.T("usb.savedForNextStart"));
        var link = UsbModeControl.Link(dongle.PnpId);
        var plan = UsbModePolicy.Plan(usb3, st.Mode, SameAdapter(_s.Revert.UsbModeLockedFor, dongle.Guid), link);
        if (plan.Note != null) return (false, Loc.T(plan.Note));
        if (!plan.RestartAdapter) return (true, Loc.T(usb3 && link is { SuperSpeed: true } ? "usb.alreadyUsb3" : "usb.savedForNextStart"));
        bool wasOn = _hc.GetSnapshot().State == HotspotState.On;
        if (wasOn)
        {
            _dhcp.StopServer(Loc.T("usb.modeTitle"));
            try { await _hc.StopAsync(); }
            catch (Exception ex) { Logger.Error(Loc.T("watchdog.failedStopHotspot") + ex.Message); return (false, Loc.T("watchdog.failedStopHotspot") + ex.Message); }
            _lastState = HotspotState.Off;   // stopped on purpose: not "stopped unexpectedly"
            _onSince = null;
            _beacon = null;
            _beaconNote = null;
        }
        await EnsureUsbModeAsync(dongle, CancellationToken.None);
        _nextRetry = DateTime.UtcNow.AddSeconds(2);
        return (true, Loc.T(usb3 ? "usb.appliedUsb3" : "usb.appliedUsb2") + (wasOn || DesiredOn ? Loc.T("usb.hotspotBackSoon") : ""));
    });

    /// <summary>
    /// The driver tweaks. The driver reads them when the adapter starts, so a running hotspot is stopped properly first,
    /// the adapter restarts once, and the watchdog starts the hotspot again.
    /// </summary>
    public Task<(bool Ok, string Message)> SetTweaksAsync(TweakSettings tweaks) => RunOpAsync(Loc.T("tweak.applying"), async () =>
    {
        if (!_isAdmin) return (false, Loc.T("tweak.needAdmin"));
        int channelBefore = DirectApFormat.ChannelToUse(_s.Channel.Direct, 0, DriverTweaks.DfsAllowed(_s.Tweaks));
        _s.Tweaks = tweaks.Copy();
        ChannelInfo.DfsUsable = _hc.Engine == HotspotEngine.Direct && DriverTweaks.DfsAllowed(_s.Tweaks);
        SaveSettings();
        Logger.Info(Loc.T("tweak.setting", DriverTweaks.Describe(_s.Tweaks)));
        var dongle = DongleInfo.Find();
        if (dongle == null || dongle.IsDisabled || UsbModeControl.Read(dongle.Guid) == null) return (true, Loc.T("tweak.savedForNextStart"));
        bool write = DriverTweaks.Plan(DriverTweaks.Wanted(_s.Tweaks), n => UsbModeControl.ReadValue(dongle.Guid, n), DriverTweaks.ReadOriginals(dongle.Guid)).RestartAdapter;
        // the radar channels switched off while the hotspot is on one (or on again): it moves with a restart of its own
        bool moves = _hc.DirectActive && channelBefore != DirectApFormat.ChannelToUse(_s.Channel.Direct, 0, DriverTweaks.DfsAllowed(_s.Tweaks));
        if (!write && !moves) return (true, Loc.T("tweak.saved"));
        bool wasOn = _hc.GetSnapshot().State == HotspotState.On;
        if (wasOn)
        {
            _dhcp.StopServer(Loc.T("tweak.title"));
            try { await _hc.StopAsync(); }
            catch (Exception ex) { Logger.Error(Loc.T("watchdog.failedStopHotspot") + ex.Message); return (false, Loc.T("watchdog.failedStopHotspot") + ex.Message); }
            _lastState = HotspotState.Off;   // stopped on purpose: not "stopped unexpectedly"
            _onSince = null;
            _beacon = null;
            _beaconNote = null;
        }
        var (changed, failed) = ApplyDriverTweaks(dongle);
        if (changed)
        {
            _tweakRestartAt = DateTime.UtcNow;
            _tweakRestartFor = TweakSignature();
            await RestartDongleAsync(dongle, CancellationToken.None);
        }
        _nextRetry = DateTime.UtcNow.AddSeconds(2);
        if (failed.Count > 0) return (false, Loc.T("tweak.writeFailed", string.Join("; ", failed)));
        return (true, Loc.T(changed ? "tweak.applied" : "tweak.saved") + (wasOn || DesiredOn ? Loc.T("usb.hotspotBackSoon") : ""));
    });

    /// <summary>
    /// Latency test: echo requests to one device on the hotspot (the first one online when none is named). null = no
    /// device to test.
    /// </summary>
    public async Task<(string Target, LatencyResult Result, bool Idle)?> TestLatencyAsync(string? ip = null, int count = 200, IProgress<int>? progress = null, CancellationToken ct = default)
    {
        var st = Status;
        ip ??= st.Clients.FirstOrDefault(c => c.Online && !string.IsNullOrEmpty(c.Ip))?.Ip;
        if (ip == null || !System.Net.IPAddress.TryParse(ip, out var addr)) return null;
        // the traffic on the hotspot adapter during the test tells an idle device from one that is streaming
        long? before = LatencyProbe.AdapterBytes(st.Go?.Id);
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        var r = await LatencyProbe.RunAsync(addr, count, progress: progress, ct: ct);
        bool idle = LatencyProbe.IsIdle(before, LatencyProbe.AdapterBytes(st.Go?.Id), System.Diagnostics.Stopwatch.GetElapsedTime(t0).TotalSeconds);
        Logger.Info(Loc.T("latency.log", ip, r.Average.ToString("0.0"), r.Jitter.ToString("0.0"), r.P99.ToString("0.0"), r.Max.ToString("0.0"), r.LossPercent.ToString("0.#"))
                    + (idle && r.Any && r.Poor ? " " + Loc.T("ui.perf.latencyIdle") : ""));
        return (ip, r, idle);
    }

    /// <summary>设置“钉住到网络（实验）”。空 = 不钉住（立即断开 D-Link 的钉住连接，热点不动）；否则下次启动热点时生效。</summary>
    public Task<string> SetPinSsidAsync(string? ssid) => RunOpAsync(Loc.T("watchdog.savingChannelSettings"), async () =>
    {
        ssid = (ssid ?? "").Trim();
        if (!ChannelPin.Available && ssid.Length > 0) return ChannelStrings.PinResetsAdapter;
        var old = (_s.Channel.PinSsid ?? "").Trim();
        _s.Channel.PinSsid = ssid;
        SaveSettings();
        _pin.SettingChanged();
        await Task.CompletedTask;
        if (old != ssid) Logger.Info(Loc.T("watchdog.settingPinNetwork") + (ssid.Length == 0 ? ChannelStrings.PinAuto : ssid));
        if (ssid.Length == 0)
        {
            if (_pin.Active) { _pin.Release(Loc.T("watchdog.setNoPin")); return ChannelStrings.PinReleasedNow; }
            return ChannelStrings.PinSavedOff;
        }
        bool on = _hc.GetSnapshot().State == HotspotState.On;
        if (on && !(_pin.Active && _pin.Status.Ssid == ssid)) return ChannelStrings.PinNextStart;
        return string.Format(ChannelStrings.PinSavedNow, ssid);
    });

    /// <summary>用内置驱动安装 / 重新安装 D-Link 驱动（需要管理员）。</summary>
    public Task<DriverInstallResult> InstallDriverAsync(DriverPackage package, IProgress<string>? progress) => RunOpAsync(DriverStrings.Busy, async () =>
    {
        Logger.Info(Loc.T("watchdog.userClicked") + (_driver.IsInstalled ? DriverStrings.ButtonReinstall : DriverStrings.ButtonInstall));
        var r = await DriverInstaller.InstallAsync(package, _store.DataDirectory, progress, CancellationToken.None);
        DongleInfo.InvalidateUsbProbe();
        _nextRetry = DateTime.MinValue;
        _failures = 0;
        _lastDongleProblem = null;
        if (r.Ok) _lastError = null;
        TrackDriver(DongleInfo.Find());
        return r;
    });

    /// <summary>扫描附近 5GHz Wi-Fi（用电脑的其它无线网卡；只有 D-Link 时热点开着不扫描）。</summary>
    public async Task<ChannelReport> ScanChannelsAsync()
    {
        var st = Status;
        bool on = st.Hotspot?.State == HotspotState.On;
        var r = await ChannelInfo.ScanAsync(st.Go?.Mac, st.Dongle?.Guid, allowDongle: !on, _s.Ssid);
        Wake();
        return r;
    }

    /// <summary>修复网络：关热点 → 处理 Default Switch / 幽灵记录 → 重启 ICS → 开热点 → 检查。</summary>
    public Task<List<string>> RepairNetworkAsync(Func<string, bool> confirm) => RunOpAsync(Loc.T("watchdog.repairingNetwork"), async () =>
    {
        var report = new List<string>();
        if (!_isAdmin) { report.Add(Loc.T("watchdog.appMustRunAsAdministrator")); return report; }
        Logger.Info(Loc.T("watchdog.startingNetworkRepair"));
        // 1. 关热点
        _dhcp.StopServer(Loc.T("watchdog.repairNetwork"));
        try { await _hc.StopAsync(); report.Add(Loc.T("watchdog.hotspotStopped2")); }
        catch (Exception ex) { report.Add(Loc.T("watchdog.failedStopHotspot") + ex.Message); }
        await Task.Delay(2000);
        // 2–4
        report.AddRange(await IcsRepair.RepairIcsAsync(_s, SaveSettings, confirm));
        // ICS just restarted: starting the hotspot within a second or two crashed the service (2026-12-19)
        _icsRestartedAt = DateTime.UtcNow;
        await Task.Delay(TimeSpan.FromSeconds(StartPolicy.SettleAfterIcsStartSeconds));
        // 5. 开热点
        DesiredOn = true;
        _failures = 0;
        try
        {
            await _hc.StartAsync(_s);
            report.Add(Loc.T("watchdog.hotspotRestarted"));
        }
        catch (Exception ex) { report.Add(Loc.T("watchdog.failedRestartHotspotWatchdogWill", ex.Message)); }
        // 6. 检查
        GoAdapterInfo? go = null;
        var dongle = DongleInfo.Find();
        for (int i = 0; i < 20 && !(go?.HasUsableIp ?? false); i++) { await Task.Delay(1000); go = NetworkInfo.FindGoAdapter(dongle?.Mac); }
        await Task.Delay(4000);
        if (go?.Ip != null)
        {
            var binds = IcsRepair.DhcpBindings();
            if (binds.Any(b => b.Ip.Equals(go.Ip))) report.Add(Loc.T("watchdog.dhcpWindowsIcsBackBound", go.Ip));
            else report.Add(Loc.T("watchdog.dhcpWindowsIcsStillNot", (binds.Count == 0 ? Loc.T("watchdog.notListening") : string.Join(Loc.T("common.enumSep"), binds.Select(b => Loc.T("common.nameBracket", b.Ip, b.Adapter))))));
            report.Add(MacUtil.SameRadio(go.Mac, dongle?.Mac) ? Loc.T("watchdog.hotspotDLinkGoMac", go.Mac, go.Ip) : Loc.T("watchdog.hotspotNotDLinkGo", go.Mac));
        }
        else report.Add(Loc.T("watchdog.hotspotAdapterDidnTGet"));
        _beacon = null;
        _beaconDueAt = DateTime.UtcNow.AddSeconds(8);
        foreach (var line in report) Logger.Info(Loc.T("watchdog.repairNetworkResults") + line);
        return report;
    });

    public Task<List<StepResult>> OptimizeAsync(Func<string, bool> confirm) => RunOpAsync(Loc.T("watchdog.runningOneClickOptimize"), async () =>
        await SystemOptimizer.RunAsync(DongleInfo.Find(), _exePath, _s, SaveSettings, confirm));

    /// <summary>还原：关闭热点，撤销本软件对系统的改动（WinNAT、转发、禁用的网卡、OVRService、防火墙、自启动）。</summary>
    public Task<List<string>> RevertAsync() => RunOpAsync(Loc.T("watchdog.revertingSystemSettings"), async () =>
    {
        DesiredOn = false;
        _skipStopCheck = true;   // checked below, with the result in the report
        _dhcp.StopServer(Loc.T("watchdog.revert"));
        try { await _hc.StopAsync(); } catch { }
        try { await RestoreRegionAsync(null, CancellationToken.None); } catch { }
        var report = await Reverter.RunAsync(_s, SaveSettings);
        ChannelInfo.DfsUsable = _hc.Engine == HotspotEngine.Direct && DriverTweaks.DfsAllowed(_s.Tweaks);
        // ICS sharing and IPv4 forwarding must be off again (otherwise VPNs such as WireGuard still fail)
        var rep = await SharingCheck.WaitUntilCleanAsync(() => SharingCheck.Check(_s), TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(2.5));
        if (rep != null)
        {
            report.AddRange(rep.Clean ? new[] { rep.OkLine() } : rep.ProblemLines().Concat(rep.AdviceLines()));
            ReportSharing(rep, Loc.T("revert.revert"), notify: false);
        }
        return report;
    });

    /// <summary>程序退出。stopHotspot = 同时关闭热点。注意：本软件提供的 DHCP 会随程序退出而停止。</summary>
    public async Task ShutdownAsync(bool stopHotspot)
    {
        try { _cts?.Cancel(); } catch { }
        try { if (_loop != null) await _loop.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
        try { _joinMonitor?.Dispose(); } catch { }
        _dhcp.StopServer(Loc.T("watchdog.appExiting"));
        if (stopHotspot || _hc.DirectActive)
        {
            // the direct access point lives inside this app: it cannot stay on, so it is at least taken down cleanly
            if (!stopHotspot)
            {
                Logger.Info(Loc.T("direct.exitStops"));
                // an instance that starts within moments (update, reinstall, restart with administrator rights) starts it again
                if (DesiredOn) DirectResume.Write(_directResumePath, DateTime.UtcNow);
            }
            try { await _hc.StopAsync().WaitAsync(TimeSpan.FromSeconds(20)); } catch (Exception ex) { Logger.Warn(Loc.T("watchdog.failedStopHotspotExit") + ex.Message); }
            try { await RestoreRegionAsync(null, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(20)); }
            catch (Exception ex) { Logger.Debug("radar region: " + ex.Message); }
            // the hotspot is off now: nothing of its internet access is left behind on the PC
            if (_isAdmin && _nat.HoldsChanges)
            {
                try { await Task.Run(() => _nat.Release()).WaitAsync(TimeSpan.FromSeconds(20)); }
                catch (Exception ex) { Logger.Debug("nat release: " + ex.Message); }
            }
        }
        else Logger.Info(Loc.T("watchdog.appExitingHotspotStays"));
    }

    public void Dispose()
    {
        try { _cts?.Cancel(); } catch { }
        try { _joinMonitor?.Dispose(); } catch { }
        _dhcp.Dispose();
    }
}
