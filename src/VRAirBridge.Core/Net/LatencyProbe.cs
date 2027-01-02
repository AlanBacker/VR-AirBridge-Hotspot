using System.Net;
using System.Net.NetworkInformation;

namespace VRAirBridge.Core.Net;

/// <summary>Round-trip times of one latency test, in milliseconds.</summary>
/// <param name="Sent">Echo requests sent.</param>
/// <param name="Lost">Requests without an answer in time.</param>
/// <param name="Average">Mean of the answers.</param>
/// <param name="Jitter">Mean difference between one answer and the next.</param>
/// <param name="P99">99 % of the answers were at least this fast.</param>
/// <param name="Max">The slowest answer.</param>
public sealed record LatencyResult(int Sent, int Lost, double Average, double Jitter, double P99, double Max)
{
    public bool Any => Sent > Lost;
    public double LossPercent => Sent == 0 ? 0 : 100.0 * Lost / Sent;

    /// <summary>The numbers of a series of round trips (null = no answer), in the order they were sent.</summary>
    public static LatencyResult From(IReadOnlyList<double?> samples)
    {
        var ok = samples.Where(s => s.HasValue).Select(s => s!.Value).ToList();
        if (ok.Count == 0) return new LatencyResult(samples.Count, samples.Count, 0, 0, 0, 0);
        double jitter = 0;
        for (int i = 1; i < ok.Count; i++) jitter += Math.Abs(ok[i] - ok[i - 1]);
        if (ok.Count > 1) jitter /= ok.Count - 1;
        var sorted = ok.OrderBy(v => v).ToList();
        int idx = Math.Clamp((int)Math.Ceiling(0.99 * sorted.Count) - 1, 0, sorted.Count - 1);
        return new LatencyResult(samples.Count, samples.Count - ok.Count, ok.Average(), jitter, sorted[idx], sorted[^1]);
    }
}

/// <summary>
/// Latency test to a device on the hotspot: echo requests ("ping") in quick succession, timed with the stopwatch (the
/// reply's own time field only counts whole milliseconds). Needs no administrator rights and sends nothing but the pings.
/// </summary>
public static class LatencyProbe
{
    public static async Task<LatencyResult> RunAsync(IPAddress target, int count = 200, int intervalMs = 50, int timeoutMs = 500,
        IProgress<int>? progress = null, CancellationToken ct = default)
    {
        var samples = new List<double?>(count);
        using var ping = new Ping();
        var payload = new byte[32];
        var options = new PingOptions(64, true);
        for (int i = 0; i < count; i++)
        {
            ct.ThrowIfCancellationRequested();
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            double? ms = null;
            try
            {
                var r = await ping.SendPingAsync(target, timeoutMs, payload, options);
                if (r.Status == IPStatus.Success) ms = System.Diagnostics.Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            }
            catch (PingException) { }
            catch (InvalidOperationException) { }
            samples.Add(ms);
            progress?.Report(i + 1);
            double spent = System.Diagnostics.Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            if (spent < intervalMs) await Task.Delay(TimeSpan.FromMilliseconds(intervalMs - spent), ct);
        }
        return LatencyResult.From(samples);
    }
}
