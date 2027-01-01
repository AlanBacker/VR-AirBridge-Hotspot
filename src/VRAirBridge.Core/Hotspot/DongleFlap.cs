namespace VRAirBridge.Core.Hotspot;

/// <summary>
/// Notices a D-Link that keeps restarting by itself. 2026-12-24: after its driver had switched it to USB 3 mode (it had
/// joined a Wi-Fi network as a client), the adapter fell off the bus 2.75 s after every start and came back a second
/// later, for hours; nothing but cutting its power ended that. Starting the hotspot, moving Wi-Fi Direct or switching
/// adapters during such a loop only makes things worse, so the watchdog must see it and stop.
/// The same evening, told to run in USB 3 mode in a socket that cannot hold it, it came back every 13.6 s instead
/// (alive for a second, then hung for twelve), which the window below has to cover as well.
/// Fed with the device's "last arrival" time; restarts the app causes itself (enable, Wi-Fi Direct move) do not count.
/// </summary>
public sealed class DongleFlap
{
    /// <summary>This many restarts ...</summary>
    public const int Restarts = 4;
    /// <summary>... within this many seconds mean "it keeps restarting".</summary>
    public const double WindowSeconds = 70;
    /// <summary>While the app itself asked for USB 3 mode, this many restarts are enough: USB 3 is then what does not hold.</summary>
    public const int RestartsUsb3 = 3;
    /// <summary>After the app itself restarted the adapter, arrivals within this many seconds are expected.</summary>
    public const double OwnGraceSeconds = 20;

    private readonly List<DateTime> _restarts = new();
    private DateTime? _lastArrival;
    private DateTime _ownUntil = DateTime.MinValue;

    /// <summary>The app is about to restart the adapter itself (enable, Wi-Fi Direct move).</summary>
    public void NoteOwnRestart(DateTime nowUtc) => _ownUntil = nowUtc.AddSeconds(OwnGraceSeconds);

    public void Reset()
    {
        _restarts.Clear();
        _lastArrival = null;
    }

    /// <summary>Restarts counted within the window.</summary>
    public int Count(DateTime nowUtc)
    {
        _restarts.RemoveAll(t => (nowUtc - t).TotalSeconds > WindowSeconds);
        return _restarts.Count;
    }

    /// <summary>
    /// Call with the device's last arrival time whenever it is known (null = not known right now).
    /// Returns true while the adapter counts as restarting by itself.
    /// </summary>
    public bool Note(DateTime? lastArrivalUtc, DateTime nowUtc, int need = Restarts)
    {
        if (lastArrivalUtc is DateTime a && a != _lastArrival)
        {
            bool first = _lastArrival == null;
            _lastArrival = a;
            // the first sighting is where we start from; arrivals right after our own restart are ours
            if (!first && a > _ownUntil && nowUtc > _ownUntil) _restarts.Add(a);
        }
        return Count(nowUtc) >= need;
    }

    public bool IsFlapping(DateTime nowUtc, int need = Restarts) => Count(nowUtc) >= need;
}
