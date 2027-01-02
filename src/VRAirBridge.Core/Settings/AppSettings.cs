using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using VRAirBridge.Core.Logging;

namespace VRAirBridge.Core.Settings;

public sealed class DhcpSettings
{
    /// <summary>auto = ICS 的 DHCP 不工作时由本软件提供；always = 总是由本软件提供；off = 不提供</summary>
    public string Mode { get; set; } = "auto";
    public string PoolStart { get; set; } = "192.168.137.100";
    public string PoolEnd { get; set; } = "192.168.137.199";
    public double LeaseHours { get; set; } = 12;
    /// <summary>可选：DHCP 选项 15（域名），留空则不下发</summary>
    public string DomainName { get; set; } = "";
    /// <summary>上行 DNS 之后追加的备用 DNS</summary>
    public List<string> FallbackDns { get; set; } = new() { "223.5.5.5", "8.8.8.8" };
}

public sealed class NatSettings
{
    /// <summary>auto = ICS 不工作时创建 WinNAT；off = 不管 NAT</summary>
    public string Mode { get; set; } = "auto";
    public string Name { get; set; } = "VRAirBridgeNat";
}

public sealed class InternetSettings
{
    /// <summary>
    /// true（默认）= 连接热点的设备可以经由电脑上网（WinNAT + IPv4 转发 + DHCP 下发 DNS）；
    /// false = 仅局域网：不做 NAT、热点网卡不转发、DHCP 不下发 DNS。电脑和头显之间的串流不受影响。
    /// </summary>
    public bool Allow { get; set; } = true;
}

public sealed class ChannelSettings
{
    /// <summary>
    /// 实验功能“钉住信道”：开热点前先让 D-Link 连到这个 Wi-Fi（5GHz），热点会跟它用同一个信道。
    /// 空 = 不钉住（默认）。驱动 / 系统不支持时会自动回退到不钉住。
    /// </summary>
    public string PinSsid { get; set; } = "";
    /// <summary>
    /// The channel of the direct access point (engine "direct"): 36, 40, 44, 48, 149, 153, 157 or 161 on 5 GHz.
    /// 0 = the adapter's driver picks one (default). -1 = the app picks the emptiest one from a scan at every start.
    /// With the radar channels switched on (Tweaks.Dfs) also 100 - 128.
    /// </summary>
    public int Direct { get; set; }
}

/// <summary>
/// Driver tweaks (see Hotspot.DriverTweaks): hidden settings of the D-Link's driver. They are written when the hotspot
/// starts; the adapter restarts once when something changed.
/// </summary>
public sealed class TweakSettings
{
    /// <summary>The hotspot announces and uses transmit beamforming.</summary>
    public bool Beamforming { get; set; }
    /// <summary>
    /// "Experimental options": the user confirmed that the options below can break the radio rules of their country
    /// and that using them is their own responsibility. Without it none of them is applied.
    /// </summary>
    public bool RiskAccepted { get; set; }
    /// <summary>No transmit power limit table.</summary>
    public bool NoPowerLimit { get; set; }
    /// <summary>The adapter does not hold back for other signals on the channel.</summary>
    public bool NoAdaptivity { get; set; }
    /// <summary>The direct hotspot may use the radar (DFS) channels 100 - 128. The adapter does not detect radar.</summary>
    public bool Dfs { get; set; }
    /// <summary>
    /// Further driver settings by name, for people who know the driver: "name": "number". Not in the interface. Applied
    /// and put back like the switch above, and only after the responsibility was accepted (see DriverTweaks.ValidExtra).
    /// </summary>
    public Dictionary<string, string> Extra { get; set; } = new();

    public TweakSettings Copy()
    {
        var c = (TweakSettings)MemberwiseClone();
        c.Extra = new Dictionary<string, string>(Extra ?? new(), StringComparer.OrdinalIgnoreCase);
        return c;
    }

    public bool Same(TweakSettings o) =>
        Beamforming == o.Beamforming && RiskAccepted == o.RiskAccepted
        && NoPowerLimit == o.NoPowerLimit && NoAdaptivity == o.NoAdaptivity && Dfs == o.Dfs
        && (Extra ?? new()).Count == (o.Extra ?? new()).Count
        && (Extra ?? new()).All(p => (o.Extra ?? new()).TryGetValue(p.Key, out var v) && v == p.Value);
}

public sealed class UiSettings
{
    /// <summary>auto = 跟随 Windows 显示语言；en | zh-CN | ja | ko</summary>
    public string Language { get; set; } = "auto";
    /// <summary>system = 跟随 Windows 应用主题；dark | light</summary>
    public string Theme { get; set; } = "system";
    /// <summary>侧栏“高级”开关：显示 DHCP 地址池、钉住信道、调试日志、Meta 残留等高级内容。</summary>
    public bool Advanced { get; set; }
    /// <summary>“开始使用”向导已完成（热点成功运行过一次或用户点了跳过）。</summary>
    public bool SetupDone { get; set; }
    /// <summary>Simple view (one on/off button, name, password, devices); false = the detailed dashboard.</summary>
    public bool Simple { get; set; } = true;
}

/// <summary>Update check against the GitHub releases of the app.</summary>
public sealed class UpdateSettings
{
    /// <summary>Check for a new version shortly after start and then once a day.</summary>
    public bool AutoCheck { get; set; } = true;
    /// <summary>When the last check finished (successfully or not), UTC.</summary>
    public DateTime? LastCheckUtc { get; set; }
    /// <summary>"1.0.3": the user clicked "Skip this version" for it; newer versions are offered again.</summary>
    public string SkippedVersion { get; set; } = "";
}

/// <summary>记录本软件对系统做过的改动，供“还原”使用。</summary>
public sealed class RevertState
{
    public List<string> DisabledAdapters { get; set; } = new();
    public List<string> ForwardingEnabledOn { get; set; } = new();
    public bool OvrServiceChangedToManual { get; set; }
    public bool NatCreatedByUs { get; set; }
    /// <summary>“钉住信道”复制到 D-Link 上的 Wi-Fi 配置文件，格式 “网卡GUID|配置文件名”。</summary>
    public List<string> PinProfilesAdded { get; set; } = new();
    /// <summary>“钉住信道”改过跃点数的 D-Link 接口（0 = 没改过）以及原来的设置。</summary>
    public int PinMetricIfIndex { get; set; }
    public bool PinMetricWasAutomatic { get; set; } = true;
    public int PinMetricPrevious { get; set; }
    /// <summary>GUID of the D-Link whose driver the app set to "USB 2.0 only" ("" = not set by the app).</summary>
    public string UsbModeLockedFor { get; set; } = "";
    /// <summary>
    /// GUID of the D-Link whose running driver the app switched to the region of the radar channels ("" = none), and
    /// when. The driver keeps that region, and lacks the ordinary 5 GHz channels, until the adapter restarts.
    /// </summary>
    public string RadarRegionFor { get; set; } = "";
    public DateTime? RadarRegionAtUtc { get; set; }
    /// <summary>Wi-Fi profiles on the D-Link that the app set from "connect automatically" to "connect manually", as "adapter GUID|profile name".</summary>
    public List<string> DongleProfilesMadeManual { get; set; } = new();
}

public sealed class AppSettings
{
    public string Ssid { get; set; } = "";
    public string Password { get; set; } = "";
    /// <summary>5GHz | 2.4GHz | Auto</summary>
    public string Band { get; set; } = "5GHz";
    /// <summary>WPA2 | WPA3Transition | WPA3</summary>
    public string Auth { get; set; } = "WPA2";
    /// <summary>开机自启动（任务计划，最高权限）</summary>
    public bool AutoStart { get; set; }
    /// <summary>软件启动时自动开热点</summary>
    public bool StartHotspotOnLaunch { get; set; } = true;
    /// <summary>最小化 / 点关闭按钮时缩到托盘（程序继续运行，DHCP 和看门狗继续工作）</summary>
    public bool MinimizeToTray { get; set; } = true;
    /// <summary>真正退出程序时保持热点开启（注意：退出后本软件提供的 DHCP 会停止）</summary>
    public bool KeepHotspotOnClose { get; set; }
    /// <summary>
    /// Run the D-Link as a USB 3 device (faster link to the PC; needs a USB 3 socket that holds it). Off = USB 2.0, which
    /// works in every socket. On by default: in a USB 2.0 socket the adapter simply runs as USB 2.0, and the app switches
    /// this off by itself when the adapter keeps restarting in USB 3 mode.
    /// </summary>
    public bool Usb3 { get; set; } = true;
    /// <summary>
    /// What starts the hotspot: auto | windows | direct. "windows" = Windows' Mobile hotspot (needs its connection
    /// sharing). "direct" = this app asks the Wi-Fi service for the access point itself: no connection sharing involved,
    /// the channel can be chosen, but the hotspot ends when the app exits. "auto" (default) = Windows' hotspot, and the
    /// direct one while Windows' connection sharing is stuck.
    /// </summary>
    public string Engine { get; set; } = "auto";
    public bool ShowDebugLog { get; set; } = true;
    public int WatchdogIntervalSeconds { get; set; } = 4;
    public DhcpSettings Dhcp { get; set; } = new();
    public NatSettings Nat { get; set; } = new();
    public InternetSettings Internet { get; set; } = new();
    public ChannelSettings Channel { get; set; } = new();
    public TweakSettings Tweaks { get; set; } = new();
    public RevertState Revert { get; set; } = new();
    public UiSettings Ui { get; set; } = new();
    public UpdateSettings Update { get; set; } = new();
    public string Notes { get; set; } =
        Loc.T("settings.notes");

    public AppSettings Clone()
    {
        var json = JsonSerializer.Serialize(this, SettingsStore.JsonOptions);
        return JsonSerializer.Deserialize<AppSettings>(json, SettingsStore.JsonOptions)!;
    }

    public static string GeneratePassword(int length = 12)
    {
        const string chars = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghjkmnpqrstuvwxyz23456789";
        var sb = new StringBuilder(length);
        for (int i = 0; i < length; i++) sb.Append(chars[RandomNumberGenerator.GetInt32(chars.Length)]);
        return sb.ToString();
    }

    /// <summary>校验热点名/密码，返回当前界面语言的错误说明；合法时返回 null。</summary>
    public static string? Validate(string ssid, string password)
    {
        if (string.IsNullOrWhiteSpace(ssid)) return Loc.T("settings.hotspotNameCannotBeEmpty");
        if (Encoding.UTF8.GetByteCount(ssid) > 32) return Loc.T("settings.hotspotNameTooLongMax");
        if (password.Length < 8 || password.Length > 63) return Loc.T("settings.passwordMustBe863");
        foreach (var c in password)
            if (c < 0x20 || c > 0x7E) return Loc.T("settings.passwordMayOnlyContainEnglish");
        return null;
    }
}

public sealed class SettingsStore
{
    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    public const string FolderName = "VRAirBridgeHotspot";
    public const string ConfigFileName = "config.json";
    public const string LeaseFileName = "dhcp-leases.json";
    /// <summary>Exists while the direct access point runs (see DirectAp.MarkerPath).</summary>
    public const string DirectMarkerFileName = "direct-ap.on";
    /// <summary>Left by an instance that exits with a direct access point running, for the instance that replaces it (see DirectResume).</summary>
    public const string DirectResumeFileName = "direct-ap.resume";
    public const string LogFolderName = "logs";

    private readonly object _lock = new();
    public string DataDirectory { get; }
    public string ConfigPath => Path.Combine(DataDirectory, ConfigFileName);
    public string LeasePath => Path.Combine(DataDirectory, LeaseFileName);
    public string LogDirectory => Path.Combine(DataDirectory, LogFolderName);
    public bool IsFirstRun { get; private set; }

    public SettingsStore(string? dataDirectory = null)
    {
        DataDirectory = dataDirectory ?? ResolveDataDirectory();
    }

    /// <summary>
    /// %LocalAppData%\VRAirBridgeHotspot: settings, DHCP leases, logs and diagnostics. Nothing is written next to the exe
    /// (versions up to 1.0.2 did; <see cref="LegacyDataMigration"/> moves those files here).
    /// </summary>
    public static string ResolveDataDirectory()
    {
        var root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrEmpty(root)) root = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        var dir = Path.Combine(root, FolderName);
        try { Directory.CreateDirectory(dir); } catch { }
        return dir;
    }

    public AppSettings Load()
    {
        lock (_lock)
        {
            AppSettings? s = null;
            if (File.Exists(ConfigPath))
            {
                try
                {
                    s = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(ConfigPath, Encoding.UTF8), JsonOptions);
                }
                catch (Exception ex)
                {
                    var bad = ConfigPath + ".bad-" + DateTime.Now.ToString("yyyyMMddHHmmss");
                    try { File.Copy(ConfigPath, bad, true); } catch { }
                    Logger.Error(Loc.T("settings.configJsonMalformedBackedUp", ex.Message, Path.GetFileName(bad)));
                }
            }
            else IsFirstRun = true;
            s ??= new AppSettings();
            s.Dhcp ??= new DhcpSettings();
            s.Nat ??= new NatSettings();
            s.Internet ??= new InternetSettings();
            s.Channel ??= new ChannelSettings();
            s.Channel.PinSsid ??= "";
            s.Tweaks ??= new TweakSettings();
            s.Tweaks.Extra = new Dictionary<string, string>(s.Tweaks.Extra ?? new(), StringComparer.OrdinalIgnoreCase);
            s.Revert ??= new RevertState();
            s.Update ??= new UpdateSettings();
            s.Update.SkippedVersion ??= "";
            s.Ui ??= new UiSettings();
            if (string.IsNullOrWhiteSpace(s.Ui.Language)) s.Ui.Language = "auto";
            if (string.IsNullOrWhiteSpace(s.Ui.Theme)) s.Ui.Theme = "system";
            s.Revert.PinProfilesAdded ??= new List<string>();
            s.Revert.DongleProfilesMadeManual ??= new List<string>();
            s.Revert.UsbModeLockedFor ??= "";
            s.Revert.RadarRegionFor ??= "";
            s.Revert.DisabledAdapters ??= new List<string>();
            s.Revert.ForwardingEnabledOn ??= new List<string>();
            s.Notes = new AppSettings().Notes;
            s.Dhcp.FallbackDns ??= new List<string>();
            if (s.WatchdogIntervalSeconds < 2 || s.WatchdogIntervalSeconds > 30) s.WatchdogIntervalSeconds = 4;
            if (s.Dhcp.LeaseHours <= 0) s.Dhcp.LeaseHours = 12;
            return s;
        }
    }

    public void Save(AppSettings s)
    {
        lock (_lock)
        {
            Directory.CreateDirectory(DataDirectory);
            var tmp = ConfigPath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(s, JsonOptions), new UTF8Encoding(false));
            File.Move(tmp, ConfigPath, true);
        }
    }
}
