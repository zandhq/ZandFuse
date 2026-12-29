namespace ZandFuse.Core.Downloads;

/// <summary>
/// Decides who downloads which bytes. Workers take pieces from the front; once everything is handed
/// out, an idle worker takes over the tail of whichever piece would finish last, split by speed, so
/// a slow link never holds up the end of a download.
/// </summary>
public sealed class SegmentMap
{
    public const long MinPiece = 1L << 20, MaxPiece = 64L << 20;
    private const long Crumb = 64 << 10;

    public sealed class Segment
    {
        internal long Position, Reserved, End, LastProgress = Environment.TickCount64;
        public required string LinkId { get; init; }
        /// <summary>Bytes per second, kept up to date by the worker.</summary>
        public double Speed { get; set; }
        public long Start => Position;
    }

    private readonly object _gate = new();
    private readonly SortedDictionary<long, long> _free = [];
    private readonly HashSet<Segment> _active = [];
    private long _missing;

    public long Size { get; }

    public SegmentMap(long size, IEnumerable<(long from, long to)>? missing = null)
    {
        Size = size;
        foreach (var (from, to) in missing ?? [(0, size)])
        {
            if (from < 0 || to > size || from >= to) continue;
            _free[from] = to;
            _missing += to - from;
        }
    }

    public long Done { get { lock (_gate) return Size - _missing; } }
    public bool Finished { get { lock (_gate) return _missing == 0; } }
    public int Active { get { lock (_gate) return _active.Count; } }

    /// <summary>Next piece for a worker running at about <paramref name="speed"/>, or null if there is nothing worth taking.</summary>
    public Segment? Take(string linkId, double speed)
    {
        lock (_gate)
        {
            if (_free.Count > 0)
            {
                var (from, to) = _free.First();
                long piece = speed <= 0 ? 4 * MinPiece : (long)Math.Clamp(speed * 8, MinPiece, MaxPiece);
                if (to - from < piece * 3 / 2) piece = to - from; // no crumbs
                _free.Remove(from);
                if (from + piece < to) _free[from + piece] = to;
                return Add(from, from + piece);
            }

            Segment? victim = null;
            double latest = 0;
            foreach (var s in _active)
            {
                long rest = s.End - s.Reserved;
                if (rest <= 0) continue;
                // A piece that went quiet counts as slower with every moment that passes.
                double idle = Math.Max(0, Environment.TickCount64 - s.LastProgress - 1000) / 1000.0;
                double eta = rest / Math.Max(1, s.Speed) + idle * 4;
                if (eta > latest) { latest = eta; victim = s; }
            }
            if (victim is null || latest < 0.7) return null;
            long remaining = victim.End - victim.Reserved;
            double victimSpeed = remaining / latest;
            double share = speed <= 0 ? 0.5 : speed / (speed + victimSpeed);
            long take = (long)(remaining * share);
            if (remaining - take < Crumb) take = remaining;   // not worth leaving a rest behind
            else if (take < Crumb) return null;               // we would only slow it down
            long end = victim.End;
            victim.End = end - take;
            if (victim.Position >= victim.End) _active.Remove(victim);
            return Add(end - take, end);
        }

        Segment Add(long from, long to)
        {
            var s = new Segment { LinkId = linkId, Position = from, Reserved = from, End = to, Speed = speed };
            _active.Add(s);
            return s;
        }
    }

    public (long from, long to) Range(Segment s) { lock (_gate) return (s.Position, s.End); }

    /// <summary>Claims up to <paramref name="want"/> bytes for writing. The claimed part can no longer be taken over.</summary>
    public int Reserve(Segment s, int want)
    {
        lock (_gate)
        {
            int n = (int)Math.Min(want, s.End - s.Position);
            s.Reserved = s.Position + Math.Max(0, n);
            return Math.Max(0, n);
        }
    }

    /// <summary>Records written bytes; true when the piece is complete.</summary>
    public bool Commit(Segment s, int bytes)
    {
        lock (_gate)
        {
            s.Position += bytes;
            s.LastProgress = Environment.TickCount64;
            _missing -= bytes;
            if (s.Position < s.End) return false;
            _active.Remove(s);
            return true;
        }
    }

    /// <summary>Gives back whatever a worker did not finish.</summary>
    public void Return(Segment s)
    {
        lock (_gate)
        {
            if (!_active.Remove(s) || s.Position >= s.End) return;
            long from = s.Position, to = s.End;
            if (_free.Remove(to, out long next)) to = next; // merge with the piece that follows
            _free[from] = to;
        }
    }

    public List<(long from, long to)> Missing()
    {
        lock (_gate)
        {
            var all = _free.Select(f => (from: f.Key, to: f.Value)).Concat(_active.Select(s => (from: s.Position, to: s.End))).Where(r => r.from < r.to).OrderBy(r => r.from);
            var merged = new List<(long from, long to)>();
            foreach (var r in all)
            {
                if (merged.Count > 0 && merged[^1].to == r.from) merged[^1] = (merged[^1].from, r.to);
                else merged.Add(r);
            }
            return merged;
        }
    }
}

/// <summary>Spaces out bytes to hold a speed limit. 0 = no limit.</summary>
public sealed class RateLimiter
{
    private readonly object _gate = new();
    private double _next;

    public long BytesPerSecond { get; set; }

    public async ValueTask TakeAsync(int bytes, CancellationToken ct)
    {
        long limit = BytesPerSecond;
        if (limit <= 0) return;
        double wait;
        lock (_gate)
        {
            double now = Environment.TickCount64 / 1000.0;
            _next = Math.Max(_next, now) + (double)bytes / limit;
            wait = _next - now - 0.05;
        }
        // Re-check in slices so lifting the limit takes effect right away.
        while (wait > 0 && BytesPerSecond > 0)
        {
            double slice = Math.Min(wait, 0.5);
            await Task.Delay(TimeSpan.FromSeconds(slice), ct).ConfigureAwait(false);
            wait -= slice;
        }
    }

    public void Reset() { lock (_gate) _next = 0; }
}
