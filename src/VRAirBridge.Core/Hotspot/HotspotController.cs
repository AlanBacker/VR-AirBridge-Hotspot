using VRAirBridge.Core.Logging;
using VRAirBridge.Core.Net;
using VRAirBridge.Core.Settings;
using Windows.Networking.Connectivity;
using Windows.Networking.NetworkOperators;

namespace VRAirBridge.Core.Hotspot;

public enum HotspotState { Unknown, On, Off, InTransition, NoUplink, Error }

public sealed record TetheringClientInfo(string Mac, IReadOnlyList<string> HostNames);

public sealed record HotspotSnapshot(
    HotspotState State,
    string? Ssid,
    string? BandText,
    string? AuthText,
    string? UplinkName,
    string? UplinkAdapterId,
    int ClientCount,
    int MaxClients,
    IReadOnlyList<TetheringClientInfo> Clients,
    string? CapabilityProblem,
    string? Error);

public sealed class HotspotException : Exception
{
    public HotspotException(string message, Exception? inner = null) : base(message, inner) { }

    /// <summary>What StartTethering answered, when that is why this was thrown.</summary>
    public TetheringOperationStatus? Status { get; init; }
    /// <summary>The start reported success, but the hotspot was off again within seconds.</summary>
    public bool WentOff { get; init; }
    /// <summary>The D-Link disappeared (reset itself) while starting; nothing is wrong with the hotspot settings.</summary>
    public bool DongleLost { get; init; }
    /// <summary>The direct access point could not start because the Wi-Fi service has no adapter ready for it right now.</summary>
    public bool NotReady { get; init; }
    /// <summary>StartTethering answered "Wi-Fi radio off": also what it says while the adapter is not ready yet.</summary>
    public bool RadioOff => Status == TetheringOperationStatus.WiFiDeviceOff || NotReady;
}

/// <summary>
/// 通过 Windows 自带“移动热点”的 WinRT API（NetworkOperatorTetheringManager）控制热点。
/// 不需要管理员权限。热点由 Windows 开在 Wi-Fi Direct 虚拟网卡上（我们只用 D-Link）。
/// 第二个引擎 <see cref="DirectAp"/>（直连）不经过 Windows 的连接共享，自己向 Wi-Fi 服务要热点；用哪个由 <see cref="Engine"/> 决定。
/// </summary>
public sealed class HotspotController
{
    public sealed record Context(NetworkOperatorTetheringManager Manager, ConnectionProfile Profile, string UplinkName, string? UplinkAdapterId);

    private static readonly TimeSpan OpTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan DirectTimeout = TimeSpan.FromSeconds(30);
    private const double DirectGraceSeconds = 6;

    /// <summary>The second engine: an access point that does not need Windows' connection sharing.</summary>
    public DirectAp Direct { get; } = new();
    /// <summary>Which engine the next start uses (the watchdog sets it before every start).</summary>
    public HotspotEngine Engine { get; set; } = HotspotEngine.Windows;
    /// <summary>The direct access point is what runs right now.</summary>
    public bool DirectActive => Direct.IsRunning;
    /// <summary>Test builds only: a name and passphrase used for the direct access point instead of the settings (never saved).</summary>
    public (string Ssid, string Passphrase)? DirectOverride { get; set; }

    /// <summary>Test builds only: every start of the direct access point fails (to see what "auto" does then).</summary>
    public bool DirectFailsForTest { get; set; }
    private DateTime? _directDownSince;

    /// <summary>实验功能“钉住信道”（可为 null = 不支持）。由看门狗设置。</summary>
    public ChannelPin? Pin { get; set; }

    /// <summary>D-Link 的网卡 GUID / MAC（看门狗每个周期设置），用来把它排除在上行之外。</summary>
    public void SetDongle(string? guid, string? mac)
    {
        lock (_uplinkLock) { _dongleGuid = guid; _dongleMac = mac; }
    }

    private static readonly TimeSpan ContextCacheFor = TimeSpan.FromSeconds(2);
    private readonly object _uplinkLock = new();
    private string? _dongleGuid, _dongleMac;
    private string? _currentUplinkId, _currentUplinkName;   // 热点运行中沿用的上行（不在网卡之间来回跳）
    private Context? _cachedContext;
    private DateTime _cachedAt;

    // 进程内去重（诊断里新建的控制器不会重复刷同样的日志）
    private static readonly object LogLock = new();
    private static string? _lastLoggedChoice;
    private static readonly HashSet<string> WarnedDifferences = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 选出上行连接，并据此创建热点管理对象。不直接用 GetInternetConnectionProfile()：它有时返回 ZeroTier 之类的虚拟网卡，
    /// 而是由 UplinkSelector 在所有连接里排序挑选（规则见那里）。热点运行中沿用当前上行，只有它丢了默认网关或连通性才换。
    /// 结果缓存 2 秒（一个周期里会调用好几次）。
    /// </summary>
    public Context GetContext()
    {
        lock (_uplinkLock)
        {
            if (_cachedContext != null && DateTime.UtcNow - _cachedAt < ContextCacheFor) return _cachedContext;
            var probe = UplinkProbe.Probe(_dongleGuid, _dongleMac);
            var candidates = probe.Entries.Select(e => e.Candidate).ToList();
            var choice = UplinkSelector.Choose(candidates, probe.WindowsDefaultAdapterId, _currentUplinkId);
            if (choice == null)
                throw new HotspotException(Loc.T("hotspot.noNetworkConnectionSharePc"));
            var entry = probe.Entries.First(e => ReferenceEquals(e.Candidate, choice.Candidate));
            var c = choice.Candidate;
            LogChoice(choice, probe, _currentUplinkId, _currentUplinkName);
            _currentUplinkId = c.AdapterId;
            _currentUplinkName = DisplayName(c);
            var mgr = NetworkOperatorTetheringManager.CreateFromConnectionProfile(entry.Profile);
            var name = c.ProfileName.Length > 0 ? c.ProfileName : c.AdapterName.Length > 0 ? c.AdapterName : "?";
            _cachedContext = new Context(mgr, entry.Profile, name, c.AdapterId);
            _cachedAt = DateTime.UtcNow;
            return _cachedContext;
        }
    }

    /// <summary>忘掉沿用的上行和缓存：热点关了 / 要重新开时调用，下次重新挑最好的连接。</summary>
    private void ResetUplink()
    {
        lock (_uplinkLock)
        {
            _currentUplinkId = null;
            _currentUplinkName = null;
            _cachedContext = null;
        }
    }

    /// <summary>只忘掉沿用的上行（保留 2 秒缓存）：热点没开时每次都按当前网络重新挑。</summary>
    private void ForgetCurrentUplink()
    {
        lock (_uplinkLock) { _currentUplinkId = null; _currentUplinkName = null; }
    }

    private void InvalidateContext()
    {
        lock (_uplinkLock) _cachedContext = null;
    }

    private static string DisplayName(UplinkCandidate c) =>
        c.AdapterName.Length > 0 ? c.AdapterName : c.ProfileName.Length > 0 ? c.ProfileName : c.AdapterId;

    /// <summary>上行选择变了才记一次；和 Windows 报告的上网连接不一致时警告（同一对只警告一次）。</summary>
    private static void LogChoice(UplinkChoice choice, UplinkProbe.Result probe, string? previousId, string? previousName)
    {
        var c = choice.Candidate;
        lock (LogLock)
        {
            var key = c.AdapterId + "|" + c.ProfileName;
            if (!string.Equals(key, _lastLoggedChoice, StringComparison.OrdinalIgnoreCase))
            {
                _lastLoggedChoice = key;
                if (previousId != null && previousName != null && !UplinkSelector.SameAdapter(previousId, c.AdapterId))
                    Logger.Warn(Loc.T("uplink.switched", previousName, DisplayName(c)));
                var details = new List<string> { c.HasIPv4Gateway ? Loc.T("uplink.hasGateway") : Loc.T("uplink.noGateway") };
                if (c.Metric is int m) details.Add(Loc.T("uplink.metric", m));
                var line = Loc.T("uplink.chosen", DisplayName(c), c.ProfileName.Length > 0 ? c.ProfileName : "?", string.Join(Loc.T("common.comma"), details));
                if (!choice.IsFallback) Logger.Info(line);
                else
                {
                    bool isWindows = UplinkSelector.SameAdapter(probe.WindowsDefaultAdapterId, c.AdapterId);
                    Logger.Warn(line);
                    Logger.Warn(isWindows ? Loc.T("uplink.fallbackWindows", DisplayName(c)) : Loc.T("uplink.fallbackVirtual", DisplayName(c)));
                }
            }

            var winId = probe.WindowsDefaultAdapterId;
            if (winId == null || UplinkSelector.SameAdapter(winId, c.AdapterId)) return;
            if (!WarnedDifferences.Add(winId + ">" + c.AdapterId)) return;
            var win = probe.Entries.Select(e => e.Candidate).FirstOrDefault(x => UplinkSelector.SameAdapter(x.AdapterId, winId));
            var winName = win == null ? winId : DisplayName(win);
            string reason;
            if (win == null) reason = Loc.T("uplink.reasonRankedLower");
            else
            {
                var x = UplinkSelector.Exclusion(win, out var marker);
                reason = x != UplinkExclusion.None ? ExclusionText(x, marker)
                    : choice.Kept ? Loc.T("uplink.reasonKeptCurrent") : Loc.T("uplink.reasonRankedLower");
            }
            Logger.Warn(Loc.T("uplink.differsFromWindows", winName, reason, DisplayName(c)));
        }
    }

    /// <summary>候选上行被排除的原因（给日志和诊断看）。</summary>
    public static string ExclusionText(UplinkExclusion x, string? marker) => x switch
    {
        UplinkExclusion.Virtual => Loc.T("uplink.reasonVirtual", marker ?? "?"),
        UplinkExclusion.WifiDirect => Loc.T("uplink.reasonWifiDirect"),
        UplinkExclusion.Dongle => Loc.T("uplink.reasonDongle"),
        UplinkExclusion.Loopback => Loc.T("uplink.reasonLoopback"),
        UplinkExclusion.NotConnected => Loc.T("uplink.reasonNotConnected"),
        _ => "-",
    };

    public static string BandText(TetheringWiFiBand b) => b switch
    {
        TetheringWiFiBand.FiveGigahertz => "5 GHz",
        TetheringWiFiBand.TwoPointFourGigahertz => "2.4 GHz",
        TetheringWiFiBand.SixGigahertz => "6 GHz",
        _ => Loc.T("hotspot.auto"),
    };

    public static TetheringWiFiBand BandFromSetting(string? s)
    {
        s = (s ?? "").Trim();
        if (s.StartsWith("5")) return TetheringWiFiBand.FiveGigahertz;
        if (s.StartsWith("2")) return TetheringWiFiBand.TwoPointFourGigahertz;
        if (s.StartsWith("6")) return TetheringWiFiBand.SixGigahertz;
        return TetheringWiFiBand.Auto;
    }

    public static TetheringWiFiAuthenticationKind AuthFromSetting(string? s)
    {
        s = (s ?? "").Trim().ToUpperInvariant();
        if (s.Contains("TRANS")) return TetheringWiFiAuthenticationKind.Wpa3TransitionMode;
        if (s.Contains('3')) return TetheringWiFiAuthenticationKind.Wpa3;
        return TetheringWiFiAuthenticationKind.Wpa2;
    }

    public static string AuthText(TetheringWiFiAuthenticationKind k) => k switch
    {
        TetheringWiFiAuthenticationKind.Wpa3 => "WPA3",
        TetheringWiFiAuthenticationKind.Wpa3TransitionMode => Loc.T("hotspot.wpa2Wpa3Transition"),
        _ => "WPA2",
    };

    public static string StateText(HotspotState s) => s switch
    {
        HotspotState.On => Loc.T("hotspot.running"),
        HotspotState.Off => Loc.T("hotspot.off"),
        HotspotState.InTransition => Loc.T("hotspot.switching"),
        HotspotState.NoUplink => Loc.T("hotspot.noNetworkShare"),
        HotspotState.Error => Loc.T("hotspot.error"),
        _ => Loc.T("hotspot.unknown"),
    };

    private static HotspotState Map(TetheringOperationalState s) => s switch
    {
        TetheringOperationalState.On => HotspotState.On,
        TetheringOperationalState.Off => HotspotState.Off,
        TetheringOperationalState.InTransition => HotspotState.InTransition,
        _ => HotspotState.Unknown,
    };

    public static string? CapabilityProblem(ConnectionProfile profile)
    {
        try
        {
            var cap = NetworkOperatorTetheringManager.GetTetheringCapabilityFromConnectionProfile(profile);
            return cap switch
            {
                TetheringCapability.Enabled => null,
                TetheringCapability.DisabledByGroupPolicy => Loc.T("hotspot.mobileHotspotDisabledByGroup"),
                TetheringCapability.DisabledByHardwareLimitation => Loc.T("hotspot.hardwareDoesnTSupportMobile"),
                TetheringCapability.DisabledByOperator => Loc.T("hotspot.mobileHotspotDisabledByOperator"),
                TetheringCapability.DisabledBySku => Loc.T("hotspot.windowsEditionDoesnTSupport"),
                TetheringCapability.DisabledByRequiredAppNotInstalled => Loc.T("hotspot.requiredSystemComponentMissing"),
                TetheringCapability.DisabledBySystemCapability => Loc.T("hotspot.systemBlocksMobileHotspotLet"),
                _ => Loc.T("hotspot.mobileHotspotUnavailableUnknownReason", cap),
            };
        }
        catch { return null; }
    }

    /// <summary>
    /// An earlier run of the app ended without stopping its direct access point (it crashed or was killed): Windows
    /// leaves such a network on the air. It is taken down here, unless Windows' own hotspot is on (the reset would end
    /// that one too; a start of the direct access point does the same reset anyway). Returns whether anything was removed.
    /// </summary>
    public bool ClearLeftoverDirect()
    {
        if (!Direct.LeftBehind || !DirectAp.Available) return false;
        // the PC was restarted since: nothing can be left, and the reset below would only disturb other Wi-Fi Direct uses
        var boot = DateTime.UtcNow - TimeSpan.FromMilliseconds(Environment.TickCount64);
        if (!DirectAp.CanStillBeOn(Direct.LeftBehindSinceUtc, boot)) { Direct.ForgetLeftBehind(); return false; }
        if (IsOnQuiet()) return false;   // Windows' hotspot runs: nothing of ours can be on the air beside it
        string? mac;
        lock (_uplinkLock) mac = _dongleMac;
        bool there = NetworkInfo.FindGoAdapter(mac) != null;
        bool ok = Direct.ClearLeftBehind();   // also forgets the note
        if (there) Logger.Write(ok ? LogLevel.Ok : LogLevel.Warn, Loc.T(ok ? "direct.leftoverCleared" : "direct.leftoverNotCleared"));
        return there && ok;
    }

    /// <summary>
    /// The channel chosen for the setting "emptiest". It is chosen when the access point starts and kept while it runs:
    /// a later scan must not make the configuration look changed.
    /// </summary>
    private int? _pickedChannel;

    /// <summary>
    /// Asked right before a hotspot starts: the direct access point (true) with the channel it will ask for (0 = the
    /// driver's choice), or Windows' own hotspot (false). A text = not now, and why (the start fails as "not ready").
    /// </summary>
    public Func<bool, int, string?>? BeforeStart { get; set; }

    private DirectApConfig DirectConfig(AppSettings s, bool pick = false)
    {
        var o = DirectOverride;
        if (s.Channel.Direct != DirectApFormat.ChannelEmptiest) _pickedChannel = null;
        else if (pick || _pickedChannel == null) _pickedChannel = ChannelPicker.Pick(ChannelInfo.Last, DateTime.Now, o?.Ssid ?? s.Ssid);
        int channel = DirectApFormat.ChannelToUse(s.Channel.Direct, _pickedChannel ?? 0, DriverTweaks.DfsAllowed(s.Tweaks));
        return DirectApFormat.FromSettings(o?.Ssid ?? s.Ssid, o?.Passphrase ?? s.Password, s.Band, channel);
    }

    /// <summary>
    /// The direct access point is on the air: started here, and a Wi-Fi Direct adapter is up. A few seconds are allowed
    /// after a start and for a short dip. When the adapter stays down (the D-Link reset itself, Windows ended the group)
    /// the handle is given back, so that the state reads "off" and the watchdog starts the hotspot again.
    /// </summary>
    private bool DirectAlive()
    {
        if (!Direct.IsRunning) return false;
        string? mac;
        lock (_uplinkLock) mac = _dongleMac;
        var now = DateTime.UtcNow;
        if (NetworkInfo.FindGoAdapter(mac) != null) { _directDownSince = null; return true; }
        if (Direct.StartedUtc is DateTime t && (now - t).TotalSeconds < DirectGraceSeconds) return true;
        _directDownSince ??= now;
        if ((now - _directDownSince.Value).TotalSeconds < DirectGraceSeconds) return true;
        _directDownSince = null;
        Logger.Warn(Loc.T("direct.wentAway"));
        Direct.Stop();
        return false;
    }

    private HotspotSnapshot DirectSnapshot()
    {
        var c = Direct.Config;
        string? upName = null, upId = null;
        try { var ctx = GetContext(); upName = ctx.UplinkName; upId = ctx.UplinkAdapterId; } catch { }   // no uplink is fine here
        return new HotspotSnapshot(HotspotState.On, c?.Ssid, c == null ? null : DirectApFormat.BandText(c.Band), c == null ? null : DirectApFormat.AuthText(c),
            upName, upId, 0, 8, Array.Empty<TetheringClientInfo>(), null, null);
    }

    /// <summary>读取 Windows 移动热点当前保存的热点名和密码（读不到返回 null）。</summary>
    public (string Ssid, string Passphrase)? TryReadCurrentConfig()
    {
        try
        {
            var cfg = GetContext().Manager.GetCurrentAccessPointConfiguration();
            return (cfg.Ssid ?? "", cfg.Passphrase ?? "");
        }
        catch { return null; }
    }

    public HotspotSnapshot GetSnapshot()
    {
        if (DirectAlive()) return DirectSnapshot();
        Context ctx;
        try { ctx = GetContext(); }
        catch (HotspotException ex)
        {
            // the direct access point needs no network connection to share: no uplink is simply "off" for it
            if (Engine == HotspotEngine.Direct)
                return new HotspotSnapshot(HotspotState.Off, null, null, null, null, null, 0, 0, Array.Empty<TetheringClientInfo>(), null, null);
            return new HotspotSnapshot(HotspotState.NoUplink, null, null, null, null, null, 0, 0, Array.Empty<TetheringClientInfo>(), null, ex.Message);
        }
        catch (Exception ex)
        {
            return new HotspotSnapshot(HotspotState.Error, null, null, null, null, null, 0, 0, Array.Empty<TetheringClientInfo>(), null, ex.Message);
        }
        try
        {
            var mgr = ctx.Manager;
            var state = Map(mgr.TetheringOperationalState);
            if (state == HotspotState.Off) ForgetCurrentUplink();   // 热点没开：下次重新挑最好的上行
            string? ssid = null, band = null, auth = null;
            try
            {
                var cfg = mgr.GetCurrentAccessPointConfiguration();
                ssid = cfg.Ssid;
                try { band = BandText(cfg.Band); } catch { }
                try { auth = AuthText(cfg.AuthenticationKind); } catch { }
            }
            catch { }
            var clients = new List<TetheringClientInfo>();
            int count = 0, max = 0;
            try { count = (int)mgr.ClientCount; max = (int)mgr.MaxClientCount; } catch { }
            if (state == HotspotState.On)
            {
                try
                {
                    foreach (var c in mgr.GetTetheringClients())
                    {
                        var names = new List<string>();
                        try { names.AddRange(c.HostNames.Select(h => h.DisplayName).Where(n => !string.IsNullOrWhiteSpace(n))); } catch { }
                        clients.Add(new TetheringClientInfo(c.MacAddress ?? "", names));
                    }
                }
                catch { }
            }
            return new HotspotSnapshot(state, ssid, band, auth, ctx.UplinkName, ctx.UplinkAdapterId, count, max, clients, CapabilityProblem(ctx.Profile), null);
        }
        catch (Exception ex)
        {
            return new HotspotSnapshot(HotspotState.Error, null, null, null, ctx.UplinkName, ctx.UplinkAdapterId, 0, 0, Array.Empty<TetheringClientInfo>(), null, ex.Message);
        }
    }

    /// <summary>把配置（SSID/密码/频段/加密）写入 Windows 热点。返回是否有改动。热点正在运行且有改动时会先关掉。</summary>
    public async Task<bool> ApplyConfigAsync(AppSettings s, CancellationToken ct = default)
    {
        if (Direct.IsRunning)
        {
            // the direct access point takes its settings at the start: changed = stop it, the caller starts it again
            if (DirectConfig(s) == _directWanted) return false;
            Logger.Info(Loc.T("hotspot.stoppingRunningHotspotApplyNew"));
            await Task.Run(Direct.Stop, ct).WaitAsync(DirectTimeout, ct);
            return true;
        }
        if (Engine == HotspotEngine.Direct) return false;   // nothing runs; Windows' own hotspot is brought up to date when it is used again
        var ctx = GetContext();
        var mgr = ctx.Manager;
        var cur = mgr.GetCurrentAccessPointConfiguration();
        var wantBand = BandFromSetting(s.Band);
        var wantAuth = AuthFromSetting(s.Auth);
        bool authApi = true;
        TetheringWiFiAuthenticationKind curAuth = TetheringWiFiAuthenticationKind.Wpa2;
        try { curAuth = cur.AuthenticationKind; } catch { authApi = false; }

        var changes = new List<string>();
        if (!string.Equals(cur.Ssid, s.Ssid, StringComparison.Ordinal)) changes.Add(Loc.T("hotspot.hotspotName", cur.Ssid, s.Ssid));
        if (!string.Equals(cur.Passphrase, s.Password, StringComparison.Ordinal)) changes.Add(Loc.T("hotspot.password"));
        TetheringWiFiBand curBand = TetheringWiFiBand.Auto;
        bool bandApi = true;
        try { curBand = cur.Band; } catch { bandApi = false; }
        if (bandApi && curBand != wantBand) changes.Add(Loc.T("hotspot.band", BandText(curBand), BandText(wantBand)));
        if (authApi && curAuth != wantAuth) changes.Add(Loc.T("hotspot.security", AuthText(curAuth), AuthText(wantAuth)));
        if (changes.Count == 0) return false;

        Logger.Info(Loc.T("hotspot.updatingHotspotConfiguration") + string.Join(Loc.T("common.listSep"), changes));
        if (mgr.TetheringOperationalState == TetheringOperationalState.On)
        {
            Logger.Info(Loc.T("hotspot.stoppingRunningHotspotApplyNew"));
            await mgr.StopTetheringAsync().AsTask(ct).WaitAsync(OpTimeout, ct);
            await Task.Delay(1500, ct);
        }
        cur.Ssid = s.Ssid;
        cur.Passphrase = s.Password;
        if (bandApi)
        {
            try
            {
                // IsBandSupported is only a pre-check and is often wrong for the dongle (5 GHz works and the beacon
                // confirms it), so this is information, not a warning; a real rejection is handled below (falls back to Auto)
                if (wantBand != TetheringWiFiBand.Auto && !cur.IsBandSupported(wantBand))
                    Logger.Info(Loc.T("hotspot.systemReportsWiFiAdapter", BandText(wantBand)));
            }
            catch { }
            cur.Band = wantBand;
        }
        if (authApi)
        {
            try
            {
                if (cur.IsAuthenticationKindSupported(wantAuth)) cur.AuthenticationKind = wantAuth;
                else Logger.Warn(Loc.T("hotspot.systemDoesnTSupportSecurity", AuthText(wantAuth), AuthText(curAuth)));
            }
            catch (Exception ex) { Logger.Warn(Loc.T("hotspot.cannotSetSecurityType") + ex.Message); }
        }
        try
        {
            await mgr.ConfigureAccessPointAsync(cur).AsTask(ct).WaitAsync(OpTimeout, ct);
        }
        catch (Exception ex) when (bandApi && wantBand != TetheringWiFiBand.Auto && ex is not OperationCanceledException)
        {
            Logger.Warn(Loc.T("hotspot.configuringHotspotFailedRetryingWith", BandText(wantBand), ex.Message));
            cur.Band = TetheringWiFiBand.Auto;
            await mgr.ConfigureAccessPointAsync(cur).AsTask(ct).WaitAsync(OpTimeout, ct);
        }
        return true;
    }

    public async Task StartAsync(AppSettings s, CancellationToken ct = default)
    {
        if (Engine == HotspotEngine.Direct)
        {
            await StartDirectAsync(s, ct);
            return;
        }
        ChannelInfo.SetKnownGoChannel(null);   // Windows chooses the channel of its own hotspot
        if (Direct.IsRunning)
        {
            Logger.Info(Loc.T("direct.switchingToWindows"));
            await Task.Run(Direct.Stop, ct).WaitAsync(DirectTimeout, ct);
        }
        if (!IsOnQuiet() && BeforeStart?.Invoke(false, 0) is string notNow) throw new HotspotException(notNow) { NotReady = true };
        if (!IsOnQuiet()) ResetUplink();   // 要新开热点：按当前网络重新挑上行
        bool pinned = false;
        if (Pin != null && !IsOnQuiet())
        {
            pinned = await Pin.BeforeStartAsync(s, ct);
            // Joining a 5 GHz network makes the Realtek USB mode switch service re-enumerate the D-Link a few seconds later
            // on some PCs. Starting the hotspot on an adapter that is about to vanish fails in confusing ways: watch it first.
            if (pinned && Pin.ConnectedJustNow && !await Pin.SurvivesAsync(ct)) PinLostDongle();
        }
        try
        {
            await StartCoreAsync(s, ct);
        }
        catch (Exception ex) when (pinned && ex is not OperationCanceledException)
        {
            if (!Pin!.DonglePresent) PinLostDongle();
            // 钉住状态下没开起来：断开 D-Link 的连接，不钉住再开一次
            Logger.Warn(Loc.T("hotspot.hotspotFailedStartWhilePinning") + ex.Message);
            Pin!.Release(Loc.T("hotspot.hotspotFailedStart"));
            Pin.Suppress((s.Channel.PinSsid ?? "").Trim(), ChannelStrings.PinFallback);
            await StartCoreAsync(s, ct);
        }
    }

    private DirectApConfig? _directWanted;

    /// <summary>
    /// Starts the access point through the Wi-Fi service itself. Windows' own hotspot is stopped first (both cannot hold
    /// the adapter), channel pinning is not used (the channel is part of the start), and a fixed channel that is refused
    /// falls back to the driver's choice.
    /// </summary>
    private async Task StartDirectAsync(AppSettings s, CancellationToken ct)
    {
        if (!DirectAp.Available) throw new HotspotException(Loc.T("direct.unavailable"));
        bool alive = DirectAlive();
        var cfg = DirectConfig(s, pick: !alive);
        if (s.Channel.Direct == DirectApFormat.ChannelEmptiest && !alive)
            Logger.Info(Loc.T(cfg.Channel > 0 ? "direct.pickedChannel" : "direct.pickedNone", cfg.Channel));
        if (alive)
        {
            if (cfg == _directWanted) { Logger.Info(Loc.T("hotspot.hotspotAlreadyRunning")); return; }
            await Task.Run(Direct.Stop, ct).WaitAsync(DirectTimeout, ct);
        }
        try
        {
            var mgr = GetContext().Manager;
            if (mgr.TetheringOperationalState == TetheringOperationalState.On)
            {
                Logger.Info(Loc.T("direct.stoppingWindowsHotspot"));
                await mgr.StopTetheringAsync().AsTask(ct).WaitAsync(OpTimeout, ct);
                await Task.Delay(1500, ct);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { }   // no uplink: Windows' hotspot cannot be on either
        if (Pin?.Active == true) Pin.Release(Loc.T("direct.pinNotUsed"));
        ResetUplink();
        Logger.Info(Loc.T("direct.starting", cfg.Ssid, DirectApFormat.BandText(cfg.Band), cfg.Channel > 0 ? cfg.Channel.ToString() : Loc.T("direct.channelAuto")));
        if (DirectFailsForTest) throw new HotspotException(Loc.T("direct.failedStart") + "test");
        if (BeforeStart?.Invoke(true, cfg.Channel) is string notNow) throw new HotspotException(notNow) { NotReady = true };
        if (ChannelInfo.IsDfs(cfg.Channel)) Logger.Warn(Loc.T("direct.dfsChannel", cfg.Channel));
        if (!DirectApFormat.AuthSupported(s.Auth)) Logger.Warn(Loc.T("direct.wpa2Only"));
        try
        {
            int asked = cfg.Channel;
            try
            {
                await RunDirectAsync(cfg, ct);
            }
            catch (DirectApException ex) when (cfg.Channel > 0 && !ex.NotReady)
            {
                // refused with a fixed channel (not allowed in this country, or the driver cannot use it): let the driver choose
                Logger.Warn(Loc.T("direct.channelRefused", cfg.Channel, ex.Message));
                asked = 0;
                await RunDirectAsync(cfg with { Channel = 0 }, ct);
            }
            _directWanted = cfg;
            _directDownSince = null;
            ChannelInfo.SetKnownGoChannel(asked > 0 ? asked : null);
        }
        catch (DirectApException ex)
        {
            throw new HotspotException(Loc.T("direct.failedStart") + ex.Message, ex) { NotReady = ex.NotReady };
        }
    }

    private async Task RunDirectAsync(DirectApConfig cfg, CancellationToken ct)
    {
        var work = Task.Run(() => Direct.Start(cfg));
        try
        {
            await work.WaitAsync(DirectTimeout, ct);
        }
        catch (TimeoutException)
        {
            // the Wi-Fi service did not answer in time: whatever it still starts is taken down again
            _ = work.ContinueWith(_ => Direct.Stop(), TaskScheduler.Default);
            throw new HotspotException(Loc.T("hotspot.startingHotspotTimedOutNo"));
        }
    }

    /// <summary>The D-Link reset itself after joining the pinned network: pinning is switched off for good on this PC.</summary>
    private void PinLostDongle()
    {
        Pin!.DisableForGood(ChannelStrings.PinResetsAdapter);
        throw new HotspotException(ChannelStrings.PinResetsAdapter) { DongleLost = true };
    }

    /// <summary>Only the on/off state, without reading the configuration and the device list.</summary>
    public HotspotState StateQuiet()
    {
        if (DirectAlive()) return HotspotState.On;
        try { return Map(GetContext().Manager.TetheringOperationalState); }
        catch (HotspotException) { return HotspotState.NoUplink; }
        catch { return HotspotState.Error; }
    }

    private bool IsOnQuiet()
    {
        if (Direct.IsRunning) return true;
        try { return GetContext().Manager.TetheringOperationalState == TetheringOperationalState.On; }
        catch { return false; }
    }

    private async Task StartCoreAsync(AppSettings s, CancellationToken ct)
    {
        await ApplyConfigAsync(s, ct);
        var ctx = GetContext();
        var problem = CapabilityProblem(ctx.Profile);
        if (problem != null) Logger.Warn(Loc.T("hotspot.systemReports") + problem);
        var mgr = ctx.Manager;
        if (mgr.TetheringOperationalState == TetheringOperationalState.On)
        {
            Logger.Info(Loc.T("hotspot.hotspotAlreadyRunning"));
            return;
        }
        Logger.Info(Loc.T("hotspot.startingHotspotNameBandUplink", s.Ssid, s.Band, ctx.UplinkName));
        NetworkOperatorTetheringOperationResult r;
        try
        {
            r = await mgr.StartTetheringAsync().AsTask(ct).WaitAsync(OpTimeout, ct);
        }
        catch (TimeoutException)
        {
            throw new HotspotException(Loc.T("hotspot.startingHotspotTimedOutNo"));
        }
        finally { InvalidateContext(); }
        if (r.Status != TetheringOperationStatus.Success)
            throw new HotspotException(Loc.T("hotspot.hotspotFailedStart2") + StatusText(r.Status) + (string.IsNullOrWhiteSpace(r.AdditionalErrorMessage) ? "" : " - " + r.AdditionalErrorMessage)) { Status = r.Status };
    }

    public async Task StopAsync(CancellationToken ct = default)
    {
        if (Direct.IsRunning)
        {
            try
            {
                await Task.Run(Direct.Stop, ct).WaitAsync(DirectTimeout, ct);
                Logger.Ok(Loc.T("hotspot.hotspotStopped"));
            }
            finally
            {
                ChannelInfo.ForgetGoChannel();
                ResetUplink();
            }
            return;
        }
        try
        {
            var ctx = GetContext();
            var mgr = ctx.Manager;
            if (mgr.TetheringOperationalState == TetheringOperationalState.Off)
            {
                Logger.Info(Loc.T("hotspot.hotspotWasNotRunning"));
                return;
            }
            var r = await mgr.StopTetheringAsync().AsTask(ct).WaitAsync(OpTimeout, ct);
            if (r.Status == TetheringOperationStatus.Success) Logger.Ok(Loc.T("hotspot.hotspotStopped"));
            else Logger.Warn(Loc.T("hotspot.stopHotspot", StatusText(r.Status)) + r.AdditionalErrorMessage);
        }
        finally
        {
            // 热点关了：断开钉住用的 D-Link 客户端连接，恢复跃点数；下次开热点重新挑上行
            Pin?.Release(Loc.T("hotspot.hotspotStopped"));
            ChannelInfo.ForgetGoChannel();
            ResetUplink();
        }
    }

    public static string StatusText(TetheringOperationStatus s) => s switch
    {
        TetheringOperationStatus.Success => Loc.T("hotspot.success"),
        TetheringOperationStatus.WiFiDeviceOff => Loc.T("hotspot.wiFiRadioOffCheck"),
        TetheringOperationStatus.OperationInProgress => Loc.T("hotspot.anotherHotspotOperationProgress"),
        TetheringOperationStatus.EntitlementCheckFailure => Loc.T("hotspot.operatorEntitlementCheckFailed"),
        TetheringOperationStatus.EntitlementCheckTimeout => Loc.T("hotspot.operatorEntitlementCheckTimedOut"),
        TetheringOperationStatus.MobileBroadbandDeviceOff => Loc.T("hotspot.mobileBroadbandDeviceOff"),
        TetheringOperationStatus.BluetoothDeviceOff => Loc.T("hotspot.bluetoothOff"),
        TetheringOperationStatus.NetworkLimitedConnectivity => Loc.T("hotspot.uplinkNetworkConnectionRestricted"),
        _ => s.ToString(),
    };

    /// <summary>“无设备连接时自动关闭热点”是否开启（null = 系统不支持查询）。</summary>
    public static bool? IsNoConnectionsTimeoutEnabled()
    {
        try { return NetworkOperatorTetheringManager.IsNoConnectionsTimeoutEnabled(); }
        catch { return null; }
    }

    public static async Task<bool> DisableNoConnectionsTimeoutAsync()
    {
        try
        {
            await NetworkOperatorTetheringManager.DisableNoConnectionsTimeoutAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(15));
            return true;
        }
        catch (Exception ex)
        {
            Logger.Debug(Loc.T("hotspot.failedTurnOffTurnOff") + ex.Message);
            return false;
        }
    }
}
