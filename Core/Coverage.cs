using System.Globalization;

namespace OpticalBeaconRx.Core;

/// <summary>
/// Which UTC seconds are recorded, as merged [start, end) runs. Built by reading only the timestamps in the
/// .ebb files (skipping the I/Q), cached per file by size and write time.
/// </summary>
public static class Coverage
{
    static readonly Dictionary<string, (long size, DateTime mtime, double lo, List<(long, long)> runs)> _cache = new();

    /// <summary>Recorded runs for every LO found (from each file's header), plus the live buffer.</summary>
    public static Dictionary<double, List<(long start, long end)>> ScanAll(string dir, BasebandStore live)
    {
        var by = new Dictionary<double, List<(long, long)>>();
        void Add(double lo, IEnumerable<(long, long)> r)
        {
            lo = Math.Round(lo, 6);
            if (!by.TryGetValue(lo, out var l)) by[lo] = l = new();
            l.AddRange(r);
        }
        if (Directory.Exists(dir))
            foreach (var f in Directory.GetFiles(dir, "*.ebb"))
                try { var (lo, runs) = FileRuns(f); if (runs.Count > 0) Add(lo, runs); } catch { }
        if (live != null && live.Count > 0)
        {
            var (s, e) = live.Span();
            var lr = new List<(long, long)>();
            for (long t = s; t <= e; t++)
            {
                if (live.Get(t) == null) continue;
                long t0 = t;
                while (t + 1 <= e && live.Get(t + 1) != null) t++;
                lr.Add((t0, t + 1));
            }
            Add(live.CarrierHz, lr);
        }
        return by.ToDictionary(kv => kv.Key, kv => Merge(kv.Value));
    }

    static (double lo, List<(long, long)> runs) FileRuns(string path)
    {
        var fi = new FileInfo(path);
        lock (_cache)
            if (_cache.TryGetValue(path, out var c) && c.size == fi.Length && c.mtime == fi.LastWriteTimeUtc) return (c.lo, c.runs);
        var runs = new List<(long, long)>();
        double lo;
        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 4096))
        using (var r = new BinaryReader(fs))
        {
            if (System.Text.Encoding.ASCII.GetString(r.ReadBytes(4)) != "EBB1") return (0, runs);
            lo = r.ReadDouble();
            int bins = r.ReadInt32();
            long rec = 8 + 8L * bins;
            long n = (fs.Length - fs.Position) / rec, p0 = fs.Position;
            long rs = -1, prev = -2;
            for (long i = 0; i < n; i++)
            {
                fs.Position = p0 + i * rec;
                long t = r.ReadInt64();
                if (t != prev + 1) { if (rs >= 0) runs.Add((rs, prev + 1)); rs = t; }
                prev = t;
            }
            if (rs >= 0) runs.Add((rs, prev + 1));
        }
        lock (_cache) _cache[path] = (fi.Length, fi.LastWriteTimeUtc, lo, runs);
        return (lo, runs);
    }

    static List<(long, long)> Merge(List<(long s, long e)> runs)
    {
        runs.Sort((a, b) => a.s.CompareTo(b.s));
        var m = new List<(long, long)>();
        foreach (var (s, e) in runs)
        {
            if (m.Count > 0 && s <= m[^1].Item2) m[^1] = (m[^1].Item1, Math.Max(m[^1].Item2, e));
            else m.Add((s, e));
        }
        return m;
    }

    /// <summary>Seconds recorded within [a, b).</summary>
    public static long PresentIn(List<(long s, long e)> runs, long a, long b)
    {
        long n = 0;
        foreach (var (s, e) in runs) { long x = Math.Max(s, a), y = Math.Min(e, b); if (y > x) n += y - x; }
        return n;
    }
}
