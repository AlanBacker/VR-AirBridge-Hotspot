using VRAirBridge.Core.Hotspot;

namespace VRAirBridge.Core;

/// <summary>
/// When it is safe to start the hotspot, and how a start is judged. Pure functions and the timings they use,
/// so they can be unit tested; the debug agent can change the timings at run time to try things on real hardware.
///
/// Background (2026-12, the author's PC): starting too early is what broke things.
/// - A D-Link that just arrived (plugged in, re-enumerated, enabled) is not ready: StartTethering answers "Wi-Fi radio off",
///   and disabling it at that moment leaves it disabled in Device Manager.
/// - Starting within a second or two of ICS (SharedAccess) starting, or of adapters being switched off and on,
///   crashed the ICS service; after that every start "succeeded" and the hotspot was off again two seconds later.
/// </summary>
public static class StartPolicy
{
    /// <summary>The D-Link must have been present this long before anything is done with it.</summary>
    public static double DongleStableSeconds { get; set; } = 8;
    /// <summary>Quiet time after Wi-Fi Direct was moved (adapters were switched off and on).</summary>
    public static double SettleAfterMoveSeconds { get; set; } = 6;
    /// <summary>Quiet time after the ICS service started.</summary>
    public static double SettleAfterIcsStartSeconds { get; set; } = 8;
    /// <summary>How long the hotspot adapter may stay without an address before the fallback address is set.</summary>
    public static double GoIpFallbackSeconds { get; set; } = 12;
    /// <summary>How long a hotspot that "started successfully" is watched before it counts as started.</summary>
    public static double VerifySeconds { get; set; } = 6;
    /// <summary>Off for this long inside the watch = it did not stay on.</summary>
    public static double VerifyOffSeconds { get; set; } = 1.5;
    /// <summary>After the D-Link joined the pinned network: how long to watch whether it resets itself.</summary>
    public static double PinWatchSeconds { get; set; } = 10;
    /// <summary>"Wi-Fi radio off" this soon after the D-Link arrived or Wi-Fi Direct was moved means "not ready yet".</summary>
    public static double RadioOffGraceSeconds { get; set; } = 45;
    /// <summary>How often "not ready yet" is retried quietly before it counts as a failure.</summary>
    public static int RadioOffQuietRetries { get; set; } = 4;
    /// <summary>The ICS service is restarted at most this often.</summary>
    public static double IcsRestartMinSeconds { get; set; } = 120;

    public static readonly IReadOnlyList<string> TunableNames = new[]
    {
        nameof(DongleStableSeconds), nameof(SettleAfterMoveSeconds), nameof(SettleAfterIcsStartSeconds), nameof(GoIpFallbackSeconds),
        nameof(VerifySeconds), nameof(VerifyOffSeconds), nameof(PinWatchSeconds), nameof(RadioOffGraceSeconds),
        nameof(RadioOffQuietRetries), nameof(IcsRestartMinSeconds),
    };

    /// <summary>Reads / changes a timing by name (debug agent). Returns the value now, or null for an unknown name.</summary>
    public static double? Tunable(string name, double? set = null)
    {
        var p = typeof(StartPolicy).GetProperties().FirstOrDefault(x => x.CanWrite && string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
        if (p == null) return null;
        if (set is double v && v >= 0 && v <= 600)
            p.SetValue(null, p.PropertyType == typeof(int) ? (object)(int)v : v);
        return Convert.ToDouble(p.GetValue(null));
    }

    /// <summary>
    /// Seconds to wait before the hotspot may be started (0 = now). Each time is "when it last happened", null = not known / long ago.
    /// </summary>
    public static double WaitBeforeStart(DateTime nowUtc, DateTime? dongleArrivedUtc, DateTime? wfdMovedUtc, DateTime? icsStartedUtc)
    {
        double wait = 0;
        void Need(DateTime? since, double seconds)
        {
            if (since is not DateTime t) return;
            double left = seconds - (nowUtc - t).TotalSeconds;
            // a time in the future (clock changed) must not block the start for long
            if (left > seconds) left = seconds;
            if (left > wait) wait = left;
        }
        Need(dongleArrivedUtc, DongleStableSeconds);
        Need(wfdMovedUtc, SettleAfterMoveSeconds);
        Need(icsStartedUtc, SettleAfterIcsStartSeconds);
        return wait;
    }

    /// <summary>StartTethering said "Wi-Fi radio off" shortly after the D-Link arrived or Wi-Fi Direct was moved: the adapter is not ready yet.</summary>
    public static bool IsRadioOffTransient(DateTime nowUtc, DateTime? dongleArrivedUtc, DateTime? wfdMovedUtc, int quietRetriesSoFar)
    {
        if (quietRetriesSoFar >= RadioOffQuietRetries) return false;
        bool Recent(DateTime? t) => t is DateTime x && (nowUtc - x).TotalSeconds < RadioOffGraceSeconds;
        return Recent(dongleArrivedUtc) || Recent(wfdMovedUtc);
    }

    /// <summary>Seconds until the next attempt to enable a disabled D-Link (it used to be tried every four seconds for ever).</summary>
    public static int EnableRetrySeconds(int failures) => failures switch { <= 0 => 0, 1 => 8, 2 => 15, 3 => 30, _ => 60 };

    /// <summary>
    /// Watches a hotspot whose start reported success: true when it is still on after <see cref="VerifySeconds"/>,
    /// false as soon as it has been off for <see cref="VerifyOffSeconds"/>. "Switching" counts as neither.
    /// </summary>
    public static async Task<bool> StaysOnAsync(Func<HotspotState> state, Func<int, Task> delay, int stepMs = 500)
    {
        int steps = Math.Max(1, (int)Math.Ceiling(VerifySeconds * 1000 / stepMs));
        int offLimit = Math.Max(1, (int)Math.Ceiling(VerifyOffSeconds * 1000 / stepMs));
        int off = 0;
        for (int i = 0; i < steps; i++)
        {
            await delay(stepMs);
            var s = state();
            if (s == HotspotState.On) off = 0;
            else if (s is HotspotState.Off or HotspotState.NoUplink or HotspotState.Error)
            {
                if (++off >= offLimit) return false;
            }
        }
        return state() == HotspotState.On;
    }
}
