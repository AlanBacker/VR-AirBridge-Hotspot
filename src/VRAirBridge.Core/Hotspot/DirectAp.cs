using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace VRAirBridge.Core.Hotspot;

/// <summary>What starts the hotspot: Windows' "Mobile hotspot", or this app talking to the Wi-Fi service itself.</summary>
public enum HotspotEngine { Windows, Direct }

/// <summary>Which engine a start uses (setting "engine": auto | windows | direct).</summary>
public static class EnginePolicy
{
    public const string Auto = "auto", Windows = "windows", Direct = "direct";

    public static string Normalize(string? setting) => (setting ?? "").Trim().ToLowerInvariant() switch
    {
        Windows => Windows,
        Direct => Direct,
        _ => Auto,
    };

    /// <summary>The setting says "direct": Windows' connection sharing is not used at all, so its state does not matter.</summary>
    public static bool AlwaysDirect(string? setting) => Normalize(setting) == Direct;

    /// <summary>
    /// auto = the direct access point wherever it suits (<see cref="DirectSuits"/>). Otherwise Windows' hotspot, and
    /// the direct access point after all when Windows' connection sharing is stuck (it would switch every hotspot off a
    /// second after it starts until the PC is restarted).
    /// </summary>
    public static HotspotEngine Choose(string? setting, bool sharingStuck, bool directSuits) => Normalize(setting) switch
    {
        Direct => HotspotEngine.Direct,
        Windows => HotspotEngine.Windows,
        _ => directSuits || sharingStuck ? HotspotEngine.Direct : HotspotEngine.Windows,
    };

    /// <summary>
    /// What "auto" asks of the direct access point: this Windows has it, it has the encryption that is set (WPA2 only),
    /// the hotspot is not meant to stay on after the app (it lives inside the app), and it has not just failed to start
    /// several times in a row.
    /// </summary>
    public static bool DirectSuits(bool available, string? auth, bool keepOnClose, bool gaveUp) =>
        available && DirectApFormat.AuthSupported(auth) && !keepOnClose && !gaveUp;
}

/// <summary>What the direct access point runs with. Channel 0 = the driver picks one in the band.</summary>
public sealed record DirectApConfig(string Ssid, string Passphrase, int Band, int Channel, string Auth, bool Transition)
{
    /// <summary>Never print the passphrase.</summary>
    public override string ToString() => $"{Ssid} band {Band} channel {Channel} {Auth}";
}

/// <summary>The pieces of a direct start that are plain data (unit tested).</summary>
public static class DirectApFormat
{
    /// <summary>Band numbers of the Wi-Fi service's start parameters (what Windows' hotspot service passes).</summary>
    public const int Band24 = 1, Band5 = 2, Band6 = 5;

    /// <summary>Channels offered for a fixed choice: 5 GHz without radar detection (indoor and upper band).</summary>
    public static readonly int[] Channels5 = { 36, 40, 44, 48, 149, 153, 157, 161 };

    /// <summary>
    /// The radar (DFS) channels offered with the "radar channels" option: the two 80 MHz blocks of the driver's region
    /// without radar marks (<see cref="DriverControl.RadarRegion"/>). The adapter does not detect radar. 52 - 64 are
    /// not to be had: no region of the driver has them unmarked.
    /// </summary>
    public static readonly int[] Channels5Radar = { 100, 104, 108, 112, 116, 120, 124, 128 };

    public static bool IsRadarOffered(int channel) => Array.IndexOf(Channels5Radar, channel) >= 0;

    /// <summary>The channels offered for a fixed choice, in order.</summary>
    public static IReadOnlyList<int> ChannelsOffered(bool radar) => radar ? Channels5.Concat(Channels5Radar).OrderBy(c => c).ToArray() : Channels5;

    /// <summary>Channel setting "the app picks the emptiest channel at every start" (0 = the driver's choice).</summary>
    public const int ChannelEmptiest = -1;

    /// <summary>A value for the channel setting: "emptiest", a 5 GHz channel, or 0 = the driver's choice.</summary>
    public static int ChannelSetting(int channel) => channel == ChannelEmptiest ? ChannelEmptiest : ChannelFor(Band5, channel);

    /// <summary>
    /// The channel to start on for a channel setting. <paramref name="picked"/> is the app's choice for "emptiest"
    /// (0 = none). A radar channel only as a fixed choice, when <paramref name="radar"/> allows it and it is one of the
    /// offered ones: anywhere else the driver refuses a hotspot (0 = the driver's choice instead).
    /// </summary>
    public static int ChannelToUse(int setting, int picked, bool radar = false)
    {
        int c = setting == ChannelEmptiest ? picked : setting;
        if (!ChannelInfo.IsDfs(c)) return c;
        return radar && setting != ChannelEmptiest && IsRadarOffered(c) ? c : 0;
    }

    /// <summary>The app's band setting (5GHz | 2.4GHz | Auto). Auto is 5 GHz here: the D-Link is a 5 GHz VR adapter.</summary>
    public static int BandId(string? bandSetting) =>
        (bandSetting ?? "").Trim().StartsWith("2.4", StringComparison.Ordinal) ? Band24 : Band5;

    public static string BandText(int band) => band switch { Band24 => "2.4 GHz", Band6 => "6 GHz", _ => "5 GHz" };

    /// <summary>
    /// The channel to ask for, or 0 = the driver's choice. Only 5 GHz channels can be asked for: with a fixed 2.4 GHz
    /// channel the D-Link's driver reports success and then sends no beacons at all (tested 2026-12-27 on 1, 6 and 11;
    /// with its own choice it comes up fine on 2.4 GHz).
    /// </summary>
    public static int ChannelFor(int band, int channel) => band == Band5 && channel is >= 36 and <= 165 ? channel : 0;

    /// <summary>
    /// Whether the direct access point does what the security setting asks for. It is always WPA2: asked for WPA3 or
    /// the mixed mode in the profile, exactly as Windows' hotspot service writes it, the D-Link still comes up as plain
    /// WPA2 (tested 2026-12-27: listed as WPA2, a WPA2 device joins, a WPA3-only one does not). So WPA2 is what is
    /// asked for, and the app says so instead of showing a security the air does not have.
    /// </summary>
    public static bool AuthSupported(string? authSetting)
    {
        var a = (authSetting ?? "").Trim();
        return a.Length == 0 || a.Equals("WPA2", StringComparison.OrdinalIgnoreCase);
    }

    public static string AuthText(DirectApConfig c) => c.Auth == "WPA3SAE" ? (c.Transition ? "WPA2/WPA3" : "WPA3") : "WPA2";

    public static DirectApConfig FromSettings(string ssid, string passphrase, string? band, int channel)
    {
        int b = BandId(band);
        return new DirectApConfig(ssid, passphrase, b, ChannelFor(b, channel), "WPA2PSK", false);
    }

    public static string MacText(ReadOnlySpan<byte> mac)
    {
        var sb = new StringBuilder(17);
        for (int i = 0; i < 6 && i < mac.Length; i++) sb.Append(i == 0 ? "" : ":").Append(mac[i].ToString("x2"));
        return sb.ToString();
    }

    /// <summary>The five markup characters as entities and everything else as it is: what Windows' hotspot service does (ATL::EscapeXML).</summary>
    public static string Escape(string s)
    {
        var sb = new StringBuilder(s.Length + 8);
        foreach (char c in s)
        {
            switch (c)
            {
                case '<': sb.Append("&lt;"); break;
                case '>': sb.Append("&gt;"); break;
                case '&': sb.Append("&amp;"); break;
                case '"': sb.Append("&quot;"); break;
                case '\'': sb.Append("&apos;"); break;
                default: sb.Append(c); break;
            }
        }
        return sb.ToString();
    }

    /// <summary>
    /// The profile of an access point for ordinary Wi-Fi devices, in the form Windows' own hotspot service hands to the
    /// Wi-Fi service (same elements, same order, same group name). Contains the passphrase: never log it.
    /// </summary>
    public static string ProfileXml(ReadOnlySpan<byte> deviceAddress, DirectApConfig c)
    {
        string dev = MacText(deviceAddress);
        return "<?xml version=\"1.0\" encoding=\"utf-8\"?><WFDProfile xmlns=\"http://www.microsoft.com/networking/WiFiDirect/profile/v1\">"
            + "  <groupName>WindowsPhoneSoftAPGroup</groupName>  <groupID>    <deviceAddress>" + dev + "</deviceAddress>    <SSID>" + Escape(c.Ssid) + "</SSID>  </groupID>"
            + "  <persistent>true</persistent>  <localSettings>    <role>GroupOwner</role>    <deviceAddress>" + dev + "</deviceAddress>  </localSettings>"
            + "  <security>   <authentication>" + c.Auth + "</authentication>   <encryption>AES</encryption>   <transitionMode>" + (c.Transition ? "true" : "false") + "</transitionMode>"
            + "    <groupKey>      <keyType>passPhrase</keyType>      <protected>false</protected>      <keyMaterial>" + Escape(c.Passphrase) + "</keyMaterial>    </groupKey>  </security></WFDProfile>";
    }

    /// <summary>
    /// The start parameters: a 28-byte head, then one entry "band, number of channels, channels". No channel = the driver
    /// picks one in that band, which is what Windows' hotspot always does; one channel = exactly that channel.
    /// </summary>
    public static byte[] StartParams(int band, IReadOnlyList<int> channels)
    {
        int data = 8 + 4 * channels.Count;
        var b = new byte[0x1C + data];
        BitConverter.GetBytes(0x200101).CopyTo(b, 0);       // type 1, revision 1, size 0x20
        b[4] = 1;
        b[6] = 1;
        BitConverter.GetBytes(1).CopyTo(b, 8);              // one band entry
        BitConverter.GetBytes(0x1C).CopyTo(b, 0xC);         // where the entries begin
        BitConverter.GetBytes(data).CopyTo(b, 0x10);        // their size
        BitConverter.GetBytes(data).CopyTo(b, 0x18);        // size of everything after the head
        BitConverter.GetBytes(band).CopyTo(b, 0x1C);
        BitConverter.GetBytes(channels.Count).CopyTo(b, 0x20);
        for (int i = 0; i < channels.Count; i++) BitConverter.GetBytes(channels[i]).CopyTo(b, 0x24 + 4 * i);
        return b;
    }

    /// <summary>The access point's own MAC and name from what a start returns (head, address, padding, length, name).</summary>
    public static (string Bssid, string Ssid)? ParseGroup(ReadOnlySpan<byte> info)
    {
        if (info.Length < 0x30) return null;
        int len = BitConverter.ToInt32(info.Slice(0xC, 4));
        if (len < 0 || len > 32) return null;
        return (MacText(info.Slice(4, 6)), Encoding.UTF8.GetString(info.Slice(0x10, len)));
    }
}

/// <summary>
/// The direct access point ends with the app, so "exit and leave the hotspot on" does not exist for it. When the app
/// is asked to exit that way (an update, a reinstall, a restart with administrator rights), it leaves a note on disk,
/// and an instance that starts within moments brings the hotspot back. The note holds a time and nothing else; it is
/// good for two minutes and not across a restart of Windows.
/// </summary>
public static class DirectResume
{
    public static readonly TimeSpan ValidFor = TimeSpan.FromMinutes(2);

    public static void Write(string? path, DateTime nowUtc)
    {
        try { if (path != null) File.WriteAllText(path, nowUtc.ToString("o", System.Globalization.CultureInfo.InvariantCulture)); } catch { }
    }

    /// <summary>Reads the note and removes it. True when it was written a moment ago, since Windows was started.</summary>
    public static bool Take(string? path, DateTime nowUtc, DateTime bootUtc)
    {
        try
        {
            if (path == null || !File.Exists(path)) return false;
            string text = File.ReadAllText(path).Trim();
            File.Delete(path);
            return DateTime.TryParse(text, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out var t)
                   && Fresh(t.ToUniversalTime(), nowUtc) && t.ToUniversalTime() > bootUtc;
        }
        catch { return false; }
    }

    public static bool Fresh(DateTime writtenUtc, DateTime nowUtc) => nowUtc >= writtenUtc.AddSeconds(-5) && nowUtc - writtenUtc <= ValidFor;
}

/// <summary>A direct start or stop failed; <see cref="Code"/> is the Win32 error of the step.</summary>
public sealed class DirectApException : Exception
{
    public DirectApException(string step, uint code) : base(step + ": " + Describe(code)) { Step = step; Code = code; }
    public string Step { get; }
    public uint Code { get; }

    /// <summary>The Wi-Fi service has no adapter ready for Wi-Fi Direct right now (it just arrived, or it restarts).</summary>
    public bool NotReady => Code is 5023 or 21 or 1167 or 0x80342002;

    private static string Describe(uint code)
    {
        try { return new Win32Exception(unchecked((int)code)).Message.TrimEnd('.', ' ', '\u3002') + " (" + code + ")"; }
        catch { return code.ToString(); }
    }
}

/// <summary>
/// An access point started straight through Windows' Wi-Fi service, with the same calls Windows' own hotspot service
/// makes (established from Windows' public debug symbols, 2026-12-27), but without "Internet Connection Sharing": the
/// Wi-Fi Direct adapter becomes a group owner that ordinary Wi-Fi devices can join, on the band and channel asked for.
/// Windows gives that adapter 192.168.137.1; addresses for the devices come from this app's own DHCP server.
/// The app stops the access point when it exits. No administrator rights needed.
/// Windows does not take the access point down when the process that started it dies (tested 2026-12-27: killed, and
/// the network stayed on the air). So a note is kept on disk while it runs (<see cref="MarkerPath"/>), and the next run
/// of the app removes what was left behind (<see cref="ClearLeftBehind"/>).
/// </summary>
public sealed class DirectAp : IDisposable
{
    private const string Dll = "wlanapi.dll";
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport(Dll)] private static extern uint WFDOpenHandleInt(uint clientVersion, out uint negotiated, out IntPtr handle);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport(Dll)] private static extern uint WFDCloseHandleInt(IntPtr h);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport(Dll)] private static extern uint WFDSetPropertyInt(IntPtr h, uint opcode, uint size, ref uint data);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport(Dll, EntryPoint = "WFDSetPropertyInt")] private static extern uint WFDSetPropertyByte(IntPtr h, uint opcode, uint size, ref byte data);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport(Dll)] private static extern uint WFDQueryPropertyInt(IntPtr h, uint opcode, out uint size, out IntPtr data);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport(Dll)] private static extern uint WFDRegisterVMgrCallerInt(IntPtr h, uint type, IntPtr reserved);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport(Dll)] private static extern uint WFDUnregisterVMgrCallerInt(IntPtr h);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport(Dll, CharSet = CharSet.Unicode)] private static extern uint WFDStartUsingGroupExInt(IntPtr h, string profileXml, byte[] startParams, out IntPtr groupInfo);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport(Dll)] private static extern uint WFDStopUsingGroupInt(IntPtr h, byte[] groupId);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport(Dll, CharSet = CharSet.Unicode)] private static extern uint WFDOpenLegacySessionInt(IntPtr h, byte[] deviceAddress, string profileXml);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport(Dll)] private static extern void WFDFreeMemoryInt(IntPtr p);

    // property numbers of the Wi-Fi service, named as Windows' hotspot service names them
    private const uint PropDeviceState = 3, PropCrossConnect = 6, PropResetRolePorts = 8, PropClientLimit = 9;
    private const uint TetheringCaller = 5, ClientLimit = 8, ClientLimitDefault = 100;

    private readonly object _lock = new();
    private IntPtr _h;
    private volatile bool _started;
    private bool _vmgr, _cross, _limit;

    public DirectApConfig? Config { get; private set; }
    public DateTime? StartedUtc { get; private set; }
    /// <summary>The access point's own MAC address (what devices see as BSSID).</summary>
    public string? Bssid { get; private set; }

    /// <summary>Started through this object and not stopped since. Whether it is still on the air: see the adapter.</summary>
    public bool IsRunning => _started;

    /// <summary>A file that exists while the access point runs (null = none is kept). It holds no name and no passphrase.</summary>
    public string? MarkerPath { get; set; }

    /// <summary>An earlier run of the app ended without stopping its access point.</summary>
    public bool LeftBehind
    {
        get
        {
            try { return !_started && MarkerPath != null && File.Exists(MarkerPath); }
            catch { return false; }
        }
    }

    /// <summary>When the access point that was left behind had been started (null = no note, or it cannot be read).</summary>
    public DateTime? LeftBehindSinceUtc
    {
        get
        {
            try
            {
                if (!LeftBehind) return null;
                return DateTime.TryParse(File.ReadAllText(MarkerPath!).Trim(), System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.RoundtripKind, out var t) ? t.ToUniversalTime() : null;
            }
            catch { return null; }
        }
    }

    /// <summary>
    /// Whether an access point started at that time can still be on the air: not when Windows was started after it
    /// (a restart of the PC ends every access point). An unknown start time counts as "can be".
    /// </summary>
    public static bool CanStillBeOn(DateTime? startedUtc, DateTime bootUtc) => startedUtc == null || startedUtc.Value >= bootUtc.AddMinutes(-1);

    /// <summary>Removes the note of an earlier run without touching the Wi-Fi service.</summary>
    public void ForgetLeftBehind()
    {
        if (!_started) DeleteMarker();
    }

    private void WriteMarker()
    {
        try { if (MarkerPath != null) File.WriteAllText(MarkerPath, DateTime.UtcNow.ToString("o", System.Globalization.CultureInfo.InvariantCulture)); } catch { }
    }

    private void DeleteMarker()
    {
        try { if (MarkerPath != null) File.Delete(MarkerPath); } catch { }
    }

    /// <summary>
    /// Takes down an access point that an earlier run of the app left on the air, with the "reset" Windows' hotspot
    /// service does before each of its own starts. That reset ends every Wi-Fi Direct role of the adapter, so the caller
    /// makes sure Windows' own hotspot is off. Returns whether the reset was accepted.
    /// </summary>
    public bool ClearLeftBehind()
    {
        lock (_lock)
        {
            if (_started) return false;
            IntPtr h = IntPtr.Zero;
            try
            {
                if (WFDOpenHandleInt(1, out _, out h) != 0) return false;
                bool vmgr = WFDRegisterVMgrCallerInt(h, TetheringCaller, IntPtr.Zero) == 0;
                uint zero = 0;
                uint r = WFDSetPropertyInt(h, PropResetRolePorts, 4, ref zero);
                if (vmgr) WFDUnregisterVMgrCallerInt(h);
                return r == 0;
            }
            catch { return false; }
            finally
            {
                try { if (h != IntPtr.Zero) WFDCloseHandleInt(h); } catch { }
                DeleteMarker();
            }
        }
    }

    /// <summary>For the moment the process dies of an error: stops the access point unless a start or stop is underway.</summary>
    public void StopIfIdle()
    {
        if (!_started || !Monitor.TryEnter(_lock, 1500)) return;
        try { StopLocked(); }
        catch { }
        finally { Monitor.Exit(_lock); }
    }

    /// <summary>Whether this Windows has the entry points at all (they are not part of the documented interface).</summary>
    public static bool Available => _available.Value;

    private static readonly Lazy<bool> _available = new(() =>
    {
        try
        {
            if (!NativeLibrary.TryLoad(Dll, typeof(DirectAp).Assembly, DllImportSearchPath.System32, out var lib)) return false;
            try
            {
                return new[] { "WFDOpenHandleInt", "WFDCloseHandleInt", "WFDSetPropertyInt", "WFDQueryPropertyInt", "WFDStartUsingGroupExInt",
                    "WFDStopUsingGroupInt", "WFDOpenLegacySessionInt", "WFDFreeMemoryInt", "WFDRegisterVMgrCallerInt", "WFDUnregisterVMgrCallerInt" }
                    .All(name => NativeLibrary.TryGetExport(lib, name, out _));
            }
            finally { NativeLibrary.Free(lib); }
        }
        catch { return false; }
    });

    /// <summary>Starts the access point (blocking; about a third of a second). Throws <see cref="DirectApException"/>.</summary>
    public void Start(DirectApConfig cfg)
    {
        lock (_lock)
        {
            if (_started) StopLocked();
            Check("open", WFDOpenHandleInt(1, out _, out _h));
            try
            {
                Check("device state", WFDQueryPropertyInt(_h, PropDeviceState, out uint size, out IntPtr state));
                var dev = new byte[6];
                try
                {
                    if (size < 10) throw new DirectApException("device state", 13);
                    Marshal.Copy(state + 4, dev, 0, 6);
                }
                finally { WFDFreeMemoryInt(state); }

                _vmgr = WFDRegisterVMgrCallerInt(_h, TetheringCaller, IntPtr.Zero) == 0;
                // "cross connect" is the switch that makes the service accept a profile with a free name (no DIRECT- prefix)
                byte one = 1;
                Check("access point mode", WFDSetPropertyByte(_h, PropCrossConnect, 1, ref one));
                _cross = true;
                uint limit = ClientLimit, zero = 0;
                _limit = WFDSetPropertyInt(_h, PropClientLimit, 4, ref limit) == 0;
                WFDSetPropertyInt(_h, PropResetRolePorts, 4, ref zero);

                string xml = DirectApFormat.ProfileXml(dev, cfg);
                var prm = DirectApFormat.StartParams(cfg.Band, cfg.Channel > 0 ? new[] { cfg.Channel } : Array.Empty<int>());
                Check("start", WFDStartUsingGroupExInt(_h, xml, prm, out IntPtr info));
                _started = true;
                if (info != IntPtr.Zero)
                {
                    try
                    {
                        var raw = new byte[0x30];
                        Marshal.Copy(info, raw, 0, raw.Length);
                        Bssid = DirectApFormat.ParseGroup(raw)?.Bssid;
                    }
                    finally { WFDFreeMemoryInt(info); }
                }
                Check("legacy session", WFDOpenLegacySessionInt(_h, dev, xml));
                Config = cfg;
                StartedUtc = DateTime.UtcNow;
                WriteMarker();
            }
            catch
            {
                StopLocked();
                throw;
            }
        }
    }

    /// <summary>Stops the access point and gives the handle back. Safe to call when nothing runs.</summary>
    public void Stop()
    {
        lock (_lock) StopLocked();
    }

    private void StopLocked()
    {
        if (_h == IntPtr.Zero) { _started = false; return; }
        bool was = _started;
        try
        {
            byte off = 0;
            uint dflt = ClientLimitDefault;
            if (_cross) WFDSetPropertyByte(_h, PropCrossConnect, 1, ref off);
            if (_limit) WFDSetPropertyInt(_h, PropClientLimit, 4, ref dflt);
            if (_started) WFDStopUsingGroupInt(_h, new byte[0x2C]);
            if (_vmgr) WFDUnregisterVMgrCallerInt(_h);
            WFDCloseHandleInt(_h);
        }
        catch { }
        _h = IntPtr.Zero;
        _started = false;
        _vmgr = _cross = _limit = false;
        Config = null;
        StartedUtc = null;
        Bssid = null;
        if (was) DeleteMarker();
    }

    private static void Check(string step, uint code)
    {
        if (code != 0) throw new DirectApException(step, code);
    }

    public void Dispose() => Stop();
}
