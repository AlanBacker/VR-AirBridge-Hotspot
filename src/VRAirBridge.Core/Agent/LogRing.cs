using VRAirBridge.Core.Logging;

namespace VRAirBridge.Core.Agent;

/// <summary>The most recent log lines with a running number, so a client can ask for "everything after number N".</summary>
public sealed class LogRing
{
    private readonly int _max;
    private readonly LinkedList<(long Seq, LogEntry Entry)> _items = new();
    private long _seq;

    public LogRing(int max = 3000) => _max = max;

    public void Attach() => Logger.EntryWritten += Add;

    public void Add(LogEntry e)
    {
        lock (_items)
        {
            _items.AddLast((++_seq, e));
            while (_items.Count > _max) _items.RemoveFirst();
        }
    }

    public long LastSeq { get { lock (_items) return _seq; } }

    /// <summary>The lines with a number above <paramref name="afterSeq"/>, at most the last <paramref name="max"/> of them.</summary>
    public List<(long Seq, LogEntry Entry)> Since(long afterSeq, int max)
    {
        lock (_items)
        {
            var list = _items.Where(i => i.Seq > afterSeq).ToList();
            return list.Count > max ? list.GetRange(list.Count - max, max) : list;
        }
    }
}
