namespace VRAirBridge.Core.Hotspot;

/// <summary>How busy one 80 MHz block is: every network in it counts by how strongly it is received.</summary>
public sealed record BlockScore(ChannelBlock Block, double Load, int Networks);

/// <summary>
/// "Emptiest channel" for the direct access point: from the last scan, the 80 MHz block with the least of other
/// people's Wi-Fi in it, and inside that block the primary channel of its strongest network (two networks that share a
/// block get along best on the same primary channel; in an empty block it is the first channel).
/// </summary>
public static class ChannelPicker
{
    /// <summary>A scan older than this says nothing about the air now.</summary>
    public static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(10);

    /// <summary>What one network adds to the load of its block.</summary>
    public static double Weight(int signalDbm) => signalDbm >= -55 ? 8 : signalDbm >= -65 ? 4 : signalDbm >= -75 ? 2 : signalDbm >= -85 ? 1 : 0.5;

    /// <summary>The blocks the hotspot may use, emptiest first (equal load: no radar before radar, then the lower block).</summary>
    public static IReadOnlyList<BlockScore> Scores(IEnumerable<NeighborBss> neighbors)
    {
        var list = neighbors.Where(n => n.Is5GHz).ToList();
        return ChannelInfo.Blocks5G.Where(b => !b.Dfs)
            .Select(b =>
            {
                var inBlock = list.Where(n => ChannelInfo.BlocksCovered(n.Channel, n.WidthMHz).Contains(b)).ToList();
                return new BlockScore(b, inBlock.Sum(n => Weight(n.SignalDbm)), inBlock.Count);
            })
            .OrderBy(s => s.Load).ThenBy(s => s.Block.First)
            .ToList();
    }

    /// <summary>The channel to start the hotspot on; 0 = nothing to go by (no scan), the driver chooses.</summary>
    /// <param name="ownSsid">The hotspot's own name: what the scan still remembers of it from before is not a neighbour.</param>
    public static int Pick(IReadOnlyList<NeighborBss>? neighbors, string? ownSsid = null)
    {
        if (neighbors == null) return 0;
        if (!string.IsNullOrEmpty(ownSsid)) neighbors = neighbors.Where(n => n.Ssid != ownSsid).ToList();
        var best = Scores(neighbors).FirstOrDefault();
        if (best == null) return 0;
        var strongest = neighbors.Where(n => n.Is5GHz && best.Block.Contains(n.Channel)).OrderByDescending(n => n.SignalDbm).FirstOrDefault();
        return strongest?.Channel ?? best.Block.First;
    }

    /// <summary>The same from a scan report; 0 when there is none, it failed or it is too old.</summary>
    public static int Pick(ChannelReport? report, DateTime now, string? ownSsid = null)
    {
        if (report == null || report.Error != null || report.ScannerName == null) return 0;
        if (now - report.Time > MaxAge || report.Time - now > TimeSpan.FromMinutes(1)) return 0;
        return Pick(report.Neighbors, ownSsid);
    }
}
