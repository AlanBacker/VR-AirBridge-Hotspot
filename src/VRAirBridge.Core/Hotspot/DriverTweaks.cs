using VRAirBridge.Core.Settings;

namespace VRAirBridge.Core.Hotspot;

/// <summary>One value of the adapter's driver key that a tweak wants (all of the driver's settings are text values).</summary>
public sealed record DriverValue(string Name, string Value);

/// <summary>What to write into the driver key. <paramref name="Value"/> null = delete the value (the driver's default).</summary>
public sealed record DriverWrite(string Name, string? Value);

/// <summary>
/// The outcome of <see cref="DriverTweaks.Plan"/>: the values to write, and what the app has to remember so that it can
/// put everything back (<paramref name="Originals"/>: name → the value before the app touched it, "" = there was none).
/// </summary>
public sealed record DriverTweakPlan(IReadOnlyList<DriverWrite> Writes, IReadOnlyDictionary<string, string> Originals)
{
    /// <summary>The driver reads its settings when the adapter starts: after a write the adapter must be restarted.</summary>
    public bool RestartAdapter => Writes.Count > 0;
}

/// <summary>What <see cref="DriverTweaks.Apply"/> did: the plan it followed and the values it could not write (name: reason).</summary>
public sealed record DriverTweakResult(DriverTweakPlan Plan, IReadOnlyList<string> Failed)
{
    /// <summary>The driver key is different now: the adapter has to restart to run with it.</summary>
    public bool Changed => Plan.Writes.Count > Failed.Count;
}

/// <summary>
/// Hidden settings of the D-Link's driver (Realtek rtwlanufb.sys 1.27.831.2023) that the app can switch. The driver reads
/// them as text values from its key under HKLM\SYSTEM\CurrentControlSet\Control\Class\{4d36e972-...}\nnnn when the adapter
/// starts; names, defaults and ranges come from the settings table inside the driver file (devtools/re-driver-knobs.md).
/// Much of the table is dead in this driver. Measured on the hardware for 1.0.6 with a headset as the receiver, these
/// changed nothing: the USB receive timeouts and "phl_ap_ps" (latency), "ApEDCAParamBE" / "StaEDCAParamBE" (the beacon's
/// WMM values stay), "TxPwrPercentage" and "ChannelPlan", "WdiGODfsError" and "DFSSupport" (a hotspot on a radar channel
/// is refused all the same; the radar channels go another way, see <see cref="DriverControl"/>), "SendPacketByTimer".
/// "EnableTxPowerLimit" and "EnableAdaptivity" are offered as experimental options although the test PC showed no
/// difference (channel 157, region Canada): which power limit binds depends on the country, the band and the channel,
/// and the adaptivity test needs a lab. Anything else can be written by hand (<see cref="Extras"/>).
/// Every value the app writes is remembered with what was there before, and put back when the tweak is switched off, on
/// "Revert" and on uninstall. The memory is a value of the same driver key (<see cref="OriginalsValue"/>): it needs
/// administrator rights to change, and it is there whatever happens to the app's settings file.
/// </summary>
public static class DriverTweaks
{
    public const string Beamforming = "beamforming";
    // outside the radio rules of most countries: only with TweakSettings.RiskAccepted
    public const string NoPowerLimit = "noPowerLimit";
    public const string NoAdaptivity = "noAdaptivity";
    /// <summary>
    /// The radar channels. Not a value of the driver key: the running driver is told another region when the hotspot
    /// starts on one of them (<see cref="DriverControl.SetRegion"/>).
    /// </summary>
    public const string Dfs = "dfs";

    /// <summary>The tweaks the app offers as a switch and that are values of the driver key.</summary>
    public static readonly IReadOnlyList<string> All = new[] { Beamforming, NoPowerLimit, NoAdaptivity };

    /// <summary>Those of them that count only with the user's consent.</summary>
    public static readonly IReadOnlyList<string> Risky = new[] { NoPowerLimit, NoAdaptivity };

    /// <summary>The driver values of one tweak.</summary>
    public static IReadOnlyList<DriverValue> ValuesOf(string tweak) => tweak switch
    {
        // The two beamforming masks (bit 2 / 3 = VHT beamformee / beamformer, 6 / 7 = the same for HE; the INF sets 340 and
        // 68: receive side only). With the beamformer bits the hotspot's beacon announces it (checked on the air, 1.0.6);
        // one mask alone changes nothing, and neither does "ExtPortBeamforming".
        Beamforming => new DriverValue[] { new("WifiBeamform_phy0", "476"), new("Wifi_RoleCap_BF", "204") },
        // 2 = by the country's table (default), 0 = no limit table: the power the adapter was calibrated for
        NoPowerLimit => new DriverValue[] { new("EnableTxPowerLimit", "0") },
        // 2 = by the country (default), 0 = never wait for other signals on the channel
        NoAdaptivity => new DriverValue[] { new("EnableAdaptivity", "0") },
        _ => Array.Empty<DriverValue>(),
    };

    /// <summary>The tweaks that are switched on. The risky ones count only after the user accepted the responsibility.</summary>
    public static IReadOnlyList<string> Enabled(TweakSettings t)
    {
        var on = new List<string>();
        if (t.Beamforming) on.Add(Beamforming);
        if (!t.RiskAccepted) return on;
        if (t.NoPowerLimit) on.Add(NoPowerLimit);
        if (t.NoAdaptivity) on.Add(NoAdaptivity);
        return on;
    }

    /// <summary>The direct hotspot may use the radar channels (see <see cref="Dfs"/>).</summary>
    public static bool DfsAllowed(TweakSettings t) => t.RiskAccepted && t.Dfs;

    // values of the driver key that are not the driver's settings, or that the app sets in its own way
    private static readonly HashSet<string> NotExtra = new(StringComparer.OrdinalIgnoreCase)
    {
        "ForcedUsbMode", "NetCfgInstanceId", "DriverDesc", "ProviderName", "DriverVersion", "DriverDate", "DriverDateData", "InfPath",
        "InfSection", "InfSectionExt", "MatchingDeviceId", "ComponentId", "Characteristics", "BusType", "NetLuidIndex",
        "DeviceInstanceID", "InstallTimeStamp", "IfTypePreStart", "NetworkInterfaceInstallTimestamp", "UpperFilters", "LowerFilters",
        "EnumPropPages32", "CoInstallers32", "NetworkAddress", "PnPCapabilities",
        // what the driver itself notes there about the USB mode
        "UsbMode", "UsbCurMode", "UsbMode2To3Cnt", "UsbMode3To2Cnt",
    };

    /// <summary>
    /// A hand-written driver setting the app is willing to write: a plain name and a whole number. Nothing else ever goes
    /// into the driver key from the settings file, which any program of the user can edit.
    /// </summary>
    public static bool ValidExtra(string? name, string? value) =>
        ValidName(name) && !string.IsNullOrEmpty(value) && value.Length <= 10 && value.All(char.IsAsciiDigit);

    /// <summary>A name the app may write in the driver key at all: plain, and none of the values Windows itself uses there.</summary>
    public static bool ValidName(string? name)
    {
        if (string.IsNullOrEmpty(name) || name.Length is < 3 or > 48 || NotExtra.Contains(name)) return false;
        if (string.Equals(name, OriginalsValue, StringComparison.OrdinalIgnoreCase)) return false;
        return char.IsAsciiLetter(name[0]) && name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');
    }

    /// <summary>The hand-written settings that count: valid ones, and only after the responsibility was accepted.</summary>
    public static IReadOnlyList<DriverValue> Extras(TweakSettings t) =>
        t.RiskAccepted && t.Extra != null
            ? t.Extra.Where(p => ValidExtra(p.Key, p.Value)).OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase).Select(p => new DriverValue(p.Key, p.Value)).ToList()
            : Array.Empty<DriverValue>();

    /// <summary>Every driver value the settings ask for. Where two tweaks set the same value, the later one wins.</summary>
    public static IReadOnlyDictionary<string, string> Wanted(TweakSettings t)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var tweak in Enabled(t))
            foreach (var v in ValuesOf(tweak)) d[v.Name] = v.Value;
        foreach (var v in Extras(t)) d[v.Name] = v.Value;
        return d;
    }

    /// <summary>
    /// What has to be written so that the driver key holds <paramref name="wanted"/> and nothing else of the app's.
    /// </summary>
    /// <param name="current">Reads one value of the driver key (null = not there).</param>
    /// <param name="originals">What the app remembered so far: name → value before the app's first write ("" = none).</param>
    public static DriverTweakPlan Plan(IReadOnlyDictionary<string, string> wanted, Func<string, string?> current, IReadOnlyDictionary<string, string> originals)
    {
        var writes = new List<DriverWrite>();
        var keep = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in wanted.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
        {
            var now = current(name);
            keep[name] = originals.TryGetValue(name, out var o) ? o : now ?? "";
            if (!string.Equals(now?.Trim(), value, StringComparison.Ordinal)) writes.Add(new DriverWrite(name, value));
        }
        foreach (var (name, original) in originals.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (wanted.ContainsKey(name) || !ValidName(name)) continue;
            var now = current(name);
            string? back = original.Length == 0 ? null : original;
            if (!string.Equals(now, back, StringComparison.Ordinal)) writes.Add(new DriverWrite(name, back));
        }
        return new DriverTweakPlan(writes, keep);
    }

    /// <summary>The value of the driver key in which the app remembers what its tweaks replaced.</summary>
    public const string OriginalsValue = "VRAirBridgeOriginals";

    /// <summary>The remembered values as one text: "name=value;name=;..." ("" = there was no such value), values escaped.</summary>
    public static string FormatOriginals(IReadOnlyDictionary<string, string> originals) =>
        string.Join(";", originals.Where(p => ValidName(p.Key)).OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase)
            .Select(p => p.Key + "=" + Uri.EscapeDataString(p.Value ?? "")));

    /// <summary>Reads <see cref="FormatOriginals"/> back. Only plain names count; a value that is not short plain text counts as "none".</summary>
    public static Dictionary<string, string> ParseOriginals(string? text)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in (text ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = part.IndexOf('=');
            if (eq <= 0) continue;
            string name = part[..eq].Trim(), value;
            try { value = Uri.UnescapeDataString(part[(eq + 1)..]); } catch { continue; }
            if (!ValidName(name)) continue;
            d[name] = value.Length > 64 || value.Any(c => c < 0x20 || c > 0x7E) ? "" : value;   // not a setting's value: the driver's default
        }
        return d;
    }

    /// <summary>What the app remembered in this adapter's driver key (empty = it changed nothing there).</summary>
    public static Dictionary<string, string> ReadOriginals(string? adapterGuid) =>
        ParseOriginals(UsbModeControl.ReadValue(adapterGuid, OriginalsValue));

    /// <summary>The network adapters (GUIDs) whose driver key holds values of the app's tweaks.</summary>
    public static IReadOnlyList<string> MarkedAdapters() => UsbModeControl.AdaptersWithValue(OriginalsValue);

    /// <summary>
    /// Makes the adapter's driver key hold <paramref name="wanted"/> and nothing else of the app's (administrator needed;
    /// an empty <paramref name="wanted"/> puts everything back). The originals are written before the first value and
    /// taken away after the last one, so nothing is ever changed without a note of what was there.
    /// </summary>
    public static DriverTweakResult Apply(string? adapterGuid, IReadOnlyDictionary<string, string> wanted) =>
        Apply(n => UsbModeControl.ReadValue(adapterGuid, n),
            // the driver's settings are text values: a value of another kind is not one of them and stays as it is
            (n, v) => UsbModeControl.IsTextOrAbsent(adapterGuid, n) ? UsbModeControl.WriteValue(adapterGuid, n, v) : "not a text value",
            wanted);

    /// <param name="read">Reads one value of the driver key (null = not there).</param>
    /// <param name="write">Writes (null = removes) one value; returns null on success, otherwise why not.</param>
    public static DriverTweakResult Apply(Func<string, string?> read, Func<string, string?, string?> write, IReadOnlyDictionary<string, string> wanted)
    {
        var before = ParseOriginals(read(OriginalsValue));
        var plan = Plan(wanted, read, before);
        var failed = new List<string>();
        bool sameMemory = before.Count == plan.Originals.Count && before.All(p => plan.Originals.TryGetValue(p.Key, out var v) && v == p.Value);
        if (plan.Writes.Count == 0 && sameMemory) return new DriverTweakResult(plan, failed);

        var all = new Dictionary<string, string>(before, StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in plan.Originals) all.TryAdd(name, value);
        if (write(OriginalsValue, FormatOriginals(all)) is string noMemory)
        {
            // nothing is written without its note
            failed.AddRange(plan.Writes.Select(w => w.Name + ": " + noMemory));
            return new DriverTweakResult(plan, failed);
        }
        var left = new Dictionary<string, string>(plan.Originals, StringComparer.OrdinalIgnoreCase);
        foreach (var w in plan.Writes)
        {
            if (write(w.Name, w.Value) is not string err) continue;
            failed.Add(w.Name + ": " + err);
            if (before.TryGetValue(w.Name, out var original)) left[w.Name] = original;   // not put back: still to do
            else if (!wanted.ContainsKey(w.Name)) left.Remove(w.Name);
        }
        write(OriginalsValue, left.Count == 0 ? null : FormatOriginals(left));
        return new DriverTweakResult(plan with { Originals = left }, failed);
    }

    /// <summary>The settings as one short text for the log and the diagnostics: "beamforming, Name=1" or "-".</summary>
    public static string Describe(TweakSettings t) => Describe(t, driverKeyOnly: false);

    /// <summary>The same; with <paramref name="driverKeyOnly"/> only what is a value of the driver key (not the radar channels).</summary>
    public static string Describe(TweakSettings t, bool driverKeyOnly)
    {
        var on = Enabled(t).ToList();
        if (!driverKeyOnly && DfsAllowed(t)) on.Add(Dfs);
        on.AddRange(Extras(t).Select(v => v.Name + "=" + v.Value));
        return on.Count == 0 ? "-" : string.Join(", ", on);
    }
}
