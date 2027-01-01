using System.Management;
using VRAirBridge.Core.Logging;
using VRAirBridge.Core.SystemSetup;
using VRAirBridge.Core.Util;

namespace VRAirBridge.Core.Hotspot;

/// <summary>A network adapter to switch on or off: connection name, interface GUID and device instance ID.</summary>
public sealed record AdapterRef(string Name, string Guid, string PnpId);

/// <summary>Method = what finally worked ("already", "wmi", "pnp", "powershell") or why it did not ("gone", "failed").</summary>
public sealed record AdapterToggleResult(bool Ok, string Method, IReadOnlyList<string> Steps)
{
    public string Trace => string.Join(" > ", Steps);
}

/// <summary>
/// Enables / disables a network adapter and checks that it really happened (administrator needed).
/// Tries, in order: MSFT_NetAdapter.Enable/Disable (fast), the device itself (pnputil, then CM_Enable_DevNode; enable only),
/// and PowerShell Enable/Disable-NetAdapter. After each step the adapter state is read back; "returned success" is not trusted.
///
/// Why the device-level step exists: an adapter that was disabled while its USB device was re-enumerating stays disabled
/// in Device Manager (code 22) and the NetAdapter-level Enable does nothing for it (2026-12-24, the D-Link on the author's PC).
/// </summary>
public static class AdapterControl
{
    /// <summary>The system calls, replaceable in tests.</summary>
    public sealed class Ops
    {
        /// <summary>true = enabled, false = disabled, null = the adapter is not there.</summary>
        public Func<AdapterRef, bool?> IsEnabled { get; init; } = SystemIsEnabled;
        /// <summary>MSFT_NetAdapter.Enable / Disable. Returns the method's return code (0 = success); throws on a WMI error.</summary>
        public Func<AdapterRef, bool, uint?> Wmi { get; init; } = SystemWmi;
        /// <summary>Enables the device itself. Returns a short result text, "ok..." on success.</summary>
        public Func<AdapterRef, string> PnpEnable { get; init; } = SystemPnpEnable;
        public Func<AdapterRef, bool, bool> PowerShell { get; init; } = (a, on) => IcsRepair.SetAdapterEnabled(a.Name, on);
        public Func<int, Task> Delay { get; init; } = ms => Task.Delay(ms);
    }

    public static readonly Ops System = new();

    public const string Auto = "auto", MethodWmi = "wmi", MethodPnp = "pnp", MethodPowerShell = "powershell";

    /// <summary>How long to wait for the state to change after a step that reported success (ms), and how often to look.</summary>
    internal const int SettleMs = 6000, PollMs = 500;

    /// <param name="only">Debugging: run a single method ("wmi", "pnp", "powershell") instead of the whole chain.</param>
    public static async Task<AdapterToggleResult> SetEnabledAsync(AdapterRef a, bool enable, Ops? ops = null, string only = Auto)
    {
        ops ??= System;
        var steps = new List<string>();
        AdapterToggleResult Done(bool ok, string method)
        {
            var r = new AdapterToggleResult(ok, method, steps);
            Logger.Debug((enable ? "adapter enable " : "adapter disable ") + a.Name + ": " + (ok ? "ok" : "FAILED") + " [" + r.Trace + "]");
            return r;
        }

        var cur = Safe(() => ops.IsEnabled(a));
        if (cur == null) { steps.Add("not present"); return Done(false, "gone"); }
        if (cur == enable) { steps.Add("already"); return Done(true, "already"); }

        var methods = new List<string> { MethodWmi };
        if (enable) methods.Add(MethodPnp);
        methods.Add(MethodPowerShell);
        if (only != Auto) methods = methods.Where(m => m == only).ToList();

        foreach (var m in methods)
        {
            bool reported;
            try
            {
                switch (m)
                {
                    case MethodWmi:
                        var rc = ops.Wmi(a, enable);
                        steps.Add("wmi=" + (rc?.ToString() ?? "not found"));
                        reported = rc == 0;
                        break;
                    case MethodPnp:
                        var text = ops.PnpEnable(a);
                        steps.Add("pnp=" + text);
                        reported = text.StartsWith("ok", StringComparison.Ordinal);
                        break;
                    default:
                        reported = ops.PowerShell(a, enable);
                        steps.Add("powershell=" + (reported ? "ok" : "failed"));
                        break;
                }
            }
            catch (Exception ex)
            {
                steps.Add(m + " threw: " + ex.Message.Trim());
                reported = false;
            }
            // a step that reported failure may still have worked (and the other way round): always read the state back
            var state = await WaitAsync(a, enable, ops, reported ? SettleMs : PollMs * 2);
            if (state == enable) return Done(true, m);
            if (state == null && !enable) { steps.Add("gone"); return Done(true, m); }   // disabling something that left: it is off
            steps.Add(state == null ? "not present" : "no effect");
        }
        return Done(false, Safe(() => ops.IsEnabled(a)) == null ? "gone" : "failed");
    }

    private static async Task<bool?> WaitAsync(AdapterRef a, bool want, Ops ops, int ms)
    {
        bool? state = null;
        for (int waited = 0; ; waited += PollMs)
        {
            state = Safe(() => ops.IsEnabled(a));
            if (state == want || waited >= ms) return state;
            await ops.Delay(PollMs);
        }
    }

    private static bool? Safe(Func<bool?> f)
    {
        try { return f(); } catch { return null; }
    }

    // ================================================================ the real thing

    private static readonly ManagementScope StdCimv2 = new(@"\\.\root\StandardCimv2");

    /// <summary>
    /// Enabled = Windows lists the adapter, its state is not "disabled", and its device is not disabled either.
    /// Both are checked because they can disagree (see the class comment).
    /// </summary>
    private static bool? SystemIsEnabled(AdapterRef a)
    {
        int? state = null;
        using (var s = new ManagementObjectSearcher(StdCimv2, new ObjectQuery("SELECT InterfaceGuid, State, InterfaceAdminStatus FROM MSFT_NetAdapter")))
            foreach (ManagementBaseObject o in s.Get())
                using (o)
                    if (string.Equals(o["InterfaceGuid"] as string, a.Guid, StringComparison.OrdinalIgnoreCase)) state = DongleInfo.EffectiveState(o);
        var dev = DevNode.Locate(a.PnpId);
        if (state == null && dev == null) return null;
        if (dev is uint d && DevNode.IsDisabled(d)) return false;
        return state == null ? null : state != 3;
    }

    private static uint? SystemWmi(AdapterRef a, bool enable)
    {
        using var s = new ManagementObjectSearcher(StdCimv2, new ObjectQuery("SELECT * FROM MSFT_NetAdapter"));
        uint? rc = null;
        foreach (ManagementObject o in s.Get())
            using (o)
            {
                if (rc != null || !string.Equals(o["InterfaceGuid"] as string, a.Guid, StringComparison.OrdinalIgnoreCase)) continue;
                // Not InvokeMethod(name, object[]): Enable/Disable have an out parameter (CmdletOutput), and with a null
                // argument array System.Management throws NullReferenceException after the call has already run.
                using var result = o.InvokeMethod(enable ? "Enable" : "Disable", (ManagementBaseObject?)null, null);
                rc = Convert.ToUInt32(result?["ReturnValue"] ?? 1u);
            }
        return rc;
    }

    private static string SystemPnpEnable(AdapterRef a)
    {
        if (string.IsNullOrWhiteSpace(a.PnpId) || a.PnpId.Contains('"')) return "no device id";
        // pnputil /enable-device exists since Windows 10 2004. Its exit code says nothing: it is 0 even when it prints
        // "Access is denied", so only the device state counts.
        string note;
        try
        {
            var exe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "pnputil.exe");
            var r = ProcessRunner.Run(exe, "/enable-device \"" + a.PnpId + "\"", 30000, ProcessRunner.OemEncoding());
            note = r.TimedOut ? "pnputil timed out" : "pnputil " + r.ExitCode;
        }
        catch (Exception ex) { note = "pnputil: " + ex.Message; }
        if (DevNode.Locate(a.PnpId) is not uint dev) return "device not found (" + note + ")";
        if (!DevNode.IsDisabled(dev)) return "ok (" + note + ")";
        int cr = DevNode.Enable(dev);
        return cr == 0 ? "ok (cfgmgr, after " + note + ")" : "cfgmgr error " + cr + " (" + note + ")";
    }

    /// <summary>When this device last arrived (plugged in, re-enumerated or enabled), UTC; null when unknown or absent.</summary>
    public static DateTime? LastArrivalUtc(string? pnpId) =>
        DevNode.Locate(pnpId) is uint dev ? DevNode.LastArrival(dev) : null;

    /// <summary>The device exists and its driver is running.</summary>
    public static bool IsStarted(string? pnpId) => DevNode.Locate(pnpId) is uint dev && DevNode.IsStarted(dev);

    /// <summary>The device is on the bus and marked "disabled" (Device Manager level).</summary>
    public static bool IsDisabled(string? pnpId) => DevNode.Locate(pnpId) is uint dev && DevNode.IsDisabled(dev);

    /// <summary>Device problem code (22 = disabled), 0 = none, null = not present.</summary>
    public static uint? Problem(string? pnpId) => DevNode.Locate(pnpId) is uint dev ? DevNode.Problem(dev) : null;
}
