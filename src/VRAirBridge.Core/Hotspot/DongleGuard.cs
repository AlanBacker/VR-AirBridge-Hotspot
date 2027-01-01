using System.Text.RegularExpressions;
using VRAirBridge.Core.Logging;
using VRAirBridge.Core.Wlan;

namespace VRAirBridge.Core.Hotspot;

/// <summary>
/// Keeps the D-Link from acting as a Wi-Fi client. Whenever it joins a network itself, the Realtek driver switches its
/// USB mode: the adapter disappears and comes back (the hotspot is gone), the driver's switch service can crash, and the
/// adapter can end up restarting every few seconds until it is unplugged (2026-10-23, 2026-12-19, 2026-12-24).
/// Windows copies the PC's saved Wi-Fi networks to every wireless adapter, the D-Link included, some of them as
/// "connect automatically": those are set to "connect manually" here. Nothing is deleted and no key is read.
/// </summary>
public static class DongleGuard
{
    private static readonly Regex AutoMode = new(@"<connectionMode>\s*auto\s*</connectionMode>", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>The profile connects by itself.</summary>
    public static bool IsAuto(string? profileXml) => profileXml != null && AutoMode.IsMatch(profileXml);

    /// <summary>
    /// Sets every "connect automatically" profile on the D-Link to "connect manually". Returns the names changed;
    /// <paramref name="failed"/> gets the ones Windows refused. Never throws.
    /// </summary>
    public static List<string> MakeProfilesManual(Guid dongle, out List<string> failed)
    {
        var done = new List<string>();
        failed = new List<string>();
        List<string> names;
        try { names = WlanNative.GetProfileNames(dongle); }
        catch (Exception ex) { Logger.Debug("dongle profiles: " + ex.Message); return done; }
        foreach (var name in names)
        {
            try
            {
                // without the plaintext flag the key stays encrypted inside the XML; it is written back as it came
                var xml = WlanNative.GetProfileXml(dongle, name, plaintextKey: false);
                if (!IsAuto(xml)) continue;
                WlanNative.SetProfileXml(dongle, ChannelPin.MakeManual(xml!));
                done.Add(name);
            }
            catch (Exception ex)
            {
                failed.Add(name);
                Logger.Debug("dongle profile \"" + name + "\": " + ex.Message);
            }
        }
        return done;
    }

    /// <summary>The profile XML with "connect automatically" instead of "connect manually" (for Revert).</summary>
    public static string MakeAuto(string profileXml) =>
        Regex.Replace(profileXml, @"<connectionMode>\s*manual\s*</connectionMode>", "<connectionMode>auto</connectionMode>", RegexOptions.IgnoreCase);

    /// <summary>Revert: sets the profiles the app changed back to "connect automatically". Returns the names done.</summary>
    public static List<string> RestoreProfiles(IEnumerable<string> entries)
    {
        var done = new List<string>();
        foreach (var entry in entries)
        {
            var parts = entry.Split('|', 2);
            if (parts.Length != 2 || !Guid.TryParse(parts[0], out var g)) continue;
            try
            {
                var xml = WlanNative.GetProfileXml(g, parts[1], plaintextKey: false);
                if (xml == null || IsAuto(xml)) continue;
                WlanNative.SetProfileXml(g, MakeAuto(xml));
                done.Add(parts[1]);
            }
            catch (Exception ex) { Logger.Debug("dongle profile \"" + parts[1] + "\": " + ex.Message); }
        }
        return done;
    }

    /// <summary>
    /// The network the D-Link is connected to as a client right now, or null. It is not disconnected here: connecting and
    /// disconnecting are exactly what makes the driver switch USB mode, so that is left to the user.
    /// </summary>
    public static string? ClientOf(Guid dongle)
    {
        try
        {
            var c = WlanNative.QueryConnection(dongle);
            if (c is not { State: 1 }) return null;
            return c.Ssid.Length > 0 ? c.Ssid : c.ProfileName;
        }
        catch (Exception ex) { Logger.Debug("dongle connection: " + ex.Message); return null; }
    }
}
