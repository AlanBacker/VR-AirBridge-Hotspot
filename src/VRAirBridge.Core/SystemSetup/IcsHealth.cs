using System.Diagnostics;

namespace VRAirBridge.Core.SystemSetup;

/// <summary>State of the Internet Connection Sharing service. StartedUtc = when its process started (null = unknown / not running).</summary>
public sealed record IcsState(string State, int ProcessId, DateTime? StartedUtc)
{
    public bool Running => string.Equals(State, "Running", StringComparison.OrdinalIgnoreCase);
    /// <summary>Starting or stopping right now.</summary>
    public bool Pending => State.Contains("Pending", StringComparison.OrdinalIgnoreCase);
    public string StateText => State.Length == 0 ? "?" : State;
}

/// <summary>
/// The Windows mobile hotspot depends on the ICS service (SharedAccess). When it crashes, StartTethering still reports
/// success and the hotspot goes off again within two seconds; Windows restarts the service only after two minutes.
/// </summary>
public static class IcsHealth
{
    public const string Service = "SharedAccess";

    public static IcsState Read()
    {
        var svc = ServiceUtil.Get(Service);
        if (svc == null) return new IcsState("", 0, null);
        DateTime? started = null;
        if (svc.ProcessId > 0)
        {
            try
            {
                using var p = Process.GetProcessById(svc.ProcessId);
                started = p.StartTime.ToUniversalTime();
            }
            catch { /* not allowed (not elevated) or gone */ }
        }
        return new IcsState(svc.State, svc.ProcessId, started);
    }
}
