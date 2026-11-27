using System.Numerics;

namespace OpticalBeaconRx.Core;

/// <summary>
/// Complex baseband at BinsPerSec, indexed by UTC second (unix). Each second holds
/// interleaved re/im floats. Mixed with an LO at CarrierHz whose phase is referenced to UTC.
/// </summary>
public sealed class BasebandStore
{
    public const int BinsPerSec = 100;
    readonly Dictionary<long, float[]> _secs = new();
    readonly object _lock = new();

    public double CarrierHz { get; set; }
    public int Count { get { lock (_lock) return _secs.Count; } }

    public void Put(long utc, float[] iq)
    {
        lock (_lock) _secs[utc] = iq;
    }

    public void Clear() { lock (_lock) _secs.Clear(); }

    /// <summary>The I/Q of one second, or null if missing.</summary>
    public float[] Get(long utc) { lock (_lock) return _secs.TryGetValue(utc, out var iq) ? iq : null; }

    public void Prune(long oldestToKeep)
    {
        lock (_lock)
        {
            var old = _secs.Keys.Where(k => k < oldestToKeep).ToList();
            foreach (var k in old) _secs.Remove(k);
        }
    }

    public (long first, long last) Span()
    {
        lock (_lock)
            return _secs.Count == 0 ? (0, -1) : (_secs.Keys.Min(), _secs.Keys.Max());
    }

    /// <summary>
    /// Integrate symbols. start = unix seconds (may be fractional), period seconds.
    /// freqOffset rotates baseband (signal at CarrierHz + freqOffset).
    /// </summary>
    public Complex[] Symbols(double start, double period, int nsym, double freqOffset, out int missingSeconds)
    {
        var res = new Complex[nsym];
        var missing = new HashSet<long>();
        double binDt = 1.0 / BinsPerSec;
        lock (_lock)
        {
            for (int n = 0; n < nsym; n++)
            {
                double t0 = start + n * period, t1 = t0 + period;
                long b0 = (long)Math.Round(t0 * BinsPerSec), b1 = (long)Math.Round(t1 * BinsPerSec);
                Complex sum = Complex.Zero;
                for (long b = b0; b < b1; b++)
                {
                    long sec = FloorDiv(b, BinsPerSec);
                    int idx = (int)(b - sec * BinsPerSec);
                    if (!_secs.TryGetValue(sec, out var iq)) { missing.Add(sec); continue; }
                    var v = new Complex(iq[2 * idx], iq[2 * idx + 1]);
                    if (freqOffset != 0)
                    {
                        double tr = (b + 0.5) * binDt - start;
                        double ph = -2 * Math.PI * freqOffset * tr;
                        v *= new Complex(Math.Cos(ph), Math.Sin(ph));
                    }
                    sum += v;
                }
                res[n] = sum;
            }
        }
        missingSeconds = missing.Count;
        return res;
    }

    /// <summary>
    /// Measure an unmodulated carrier over [fromSec, toSec) from 1 s phasors: frequency offset from the LO (Hz,
    /// unambiguous range +/-0.5 Hz), carrier S/N in a 1 Hz bandwidth (dB) and the number of seconds used.
    /// A modulated (e.g. BPSK) signal reads as weaker / noisier - this is a carrier measurement.
    /// </summary>
    public bool MeasureOffset(long fromSec, long toSec, out double offsetHz, out double snrDb, out int used)
    {
        offsetHz = double.NaN; snrDb = double.NaN; used = 0;
        var ph = new List<(long t, Complex z)>();
        lock (_lock)
        {
            for (long s = fromSec; s < toSec; s++)
            {
                if (!_secs.TryGetValue(s, out var iq)) continue;
                Complex z = Complex.Zero;
                for (int b = 0; b < BinsPerSec; b++) z += new Complex(iq[2 * b], iq[2 * b + 1]);
                ph.Add((s, z / BinsPerSec));
            }
        }
        if (ph.Count < 4) return false;

        // frequency: maximise the coherent sum |sum z_k e^{-j2pi f t_k}| over the whole window.
        // Uses all the integration gain, so it works on weak carriers. Grid over +/-0.5 Hz, then parabolic refine.
        double t0 = ph[0].t;
        Complex Derot(Complex z, double t, double f) { double a = -2 * Math.PI * f * (t - t0); return z * new Complex(Math.Cos(a), Math.Sin(a)); }
        double Power(double f) { Complex sm = Complex.Zero; foreach (var p in ph) sm += Derot(p.z, p.t, f); return sm.Magnitude * sm.Magnitude; }
        double span = ph[^1].t - t0 + 1;
        double step = 1.0 / (4 * span);
        double bestF = 0, bestP = -1;
        for (double f = -0.5; f <= 0.5 + 1e-12; f += step) { double pw = Power(f); if (pw > bestP) { bestP = pw; bestF = f; } }
        for (int it = 0; it < 4; it++)
        {
            double p0 = Power(bestF - step), p1 = Power(bestF), p2 = Power(bestF + step);
            double den = p0 - 2 * p1 + p2;
            double d = den < 0 ? Math.Clamp(0.5 * (p0 - p2) / den, -1, 1) : 0;
            bestF += d * step; step /= 4;
        }
        offsetHz = bestF;
        used = ph.Count;
        // S/N in 1 Hz: each phasor is a 1 s integration (1 Hz noise bandwidth).
        // Carrier = mean of the de-rotated phasors; noise = their scatter about that mean.
        Complex c = Complex.Zero;
        double fo = offsetHz;
        var dz = ph.Select(p => Derot(p.z, p.t, fo)).ToList();
        foreach (var z in dz) c += z;
        c /= dz.Count;
        double noise = 0;
        foreach (var z in dz) noise += (z - c).Magnitude * (z - c).Magnitude;
        noise /= Math.Max(1, dz.Count - 1);
        snrDb = noise <= 0 ? 99 : 10 * Math.Log10(c.Magnitude * c.Magnitude / noise);
        return true;
    }
    /// <summary>
    /// Zoom spectrum of the complex baseband: Hann-windowed FFT of the last n bins (n a power of 2)
    /// ending at the end of second 'lastSec'. Returns power in dB ordered from -BinsPerSec/2 to
    /// +BinsPerSec/2 Hz relative to the LO, the bin width, and the fraction of the window present.
    /// </summary>
    public float[] ZoomSpectrum(long lastSec, int n, out double hzPerBin, out double present)
    {
        hzPerBin = BinsPerSec / (double)n;
        var re = new double[n]; var im = new double[n];
        long firstBin = (lastSec + 1) * BinsPerSec - n;
        int have = 0;
        lock (_lock)
        {
            for (int i = 0; i < n; i++)
            {
                long b = firstBin + i;
                long sec = FloorDiv(b, BinsPerSec);
                if (!_secs.TryGetValue(sec, out var iq)) continue;
                int k = (int)(b - sec * BinsPerSec);
                double w = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / n);
                re[i] = iq[2 * k] * w; im[i] = iq[2 * k + 1] * w;
                have++;
            }
        }
        present = have / (double)n;
        new Fft(n).Transform(re, im);
        var db = new float[n];
        double norm = 1.0 / ((double)n * n);
        for (int j = 0; j < n; j++)
        {
            int k = (j + n / 2) % n;     // fftshift: j=0 -> -BinsPerSec/2
            db[j] = (float)(10 * Math.Log10((re[k] * re[k] + im[k] * im[k]) * norm + 1e-24));
        }
        return db;
    }

    /// <summary>Copy all seconds from another store (same LO frequency assumed).</summary>
    public void MergeFrom(BasebandStore other)
    {
        Dictionary<long, float[]> copy;
        lock (other._lock) copy = new Dictionary<long, float[]>(other._secs);
        lock (_lock) foreach (var kv in copy) _secs[kv.Key] = kv.Value;
        if (CarrierHz <= 0) CarrierHz = other.CarrierHz;
    }

    /// <summary>Seconds of [start, start+duration) that are present.</summary>
    public int CountPresent(double start, double duration)
    {
        long s0 = (long)Math.Floor(start), s1 = (long)Math.Ceiling(start + duration);
        int n = 0;
        lock (_lock) for (long s = s0; s < s1; s++) if (_secs.ContainsKey(s)) n++;
        return n;
    }

    /// <summary>
    /// Load .ebb files in a folder that overlap [start, start+duration) and have the given LO.
    /// File names begin with the UTC start of the data (yyyyMMdd_HHmmss).
    /// </summary>
    public static BasebandStore LoadFolder(string dir, double start, double duration, double carrierHz, Action<string> log)
    {
        var st = new BasebandStore { CarrierHz = carrierHz };
        if (!Directory.Exists(dir)) return st;
        foreach (var f in Directory.GetFiles(dir, "*.ebb"))
        {
            string name = Path.GetFileName(f);
            if (name.Length < 15 || !DateTime.TryParseExact(name[..15], "yyyyMMdd_HHmmss", null,
                    System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var t0)) continue;
            double fs = (t0 - DateTime.UnixEpoch).TotalSeconds;
            double fe = (File.GetLastWriteTimeUtc(f) - DateTime.UnixEpoch).TotalSeconds;
            if (fs > start + duration || fe < start) continue;
            try
            {
                var one = Load(f);
                if (Math.Abs(one.CarrierHz - carrierHz) > 1e-6) continue;
                st.MergeFrom(one);
                log?.Invoke($"  loaded {name} ({one.Count} s)");
            }
            catch (Exception ex) { log?.Invoke($"  skip {name}: {ex.Message}"); }
        }
        return st;
    }

    static long FloorDiv(long a, long b) => a >= 0 ? a / b : -((-a + b - 1) / b);

    // ---- File I/O: "EBB1", double carrierHz, int binsPerSec, then records {long utc, float[2*bins]} ----

    public static void WriteHeader(BinaryWriter w, double carrierHz)
    {
        w.Write("EBB1"u8.ToArray()); w.Write(carrierHz); w.Write(BinsPerSec);
    }

    public static void WriteRecord(BinaryWriter w, long utc, float[] iq)
    {
        w.Write(utc);
        foreach (var f in iq) w.Write(f);
    }

    public void Save(string path)
    {
        using var w = new BinaryWriter(File.Create(path));
        WriteHeader(w, CarrierHz);
        lock (_lock)
            foreach (var kv in _secs.OrderBy(k => k.Key)) WriteRecord(w, kv.Key, kv.Value);
    }

    public static BasebandStore Load(string path)
    {
        var st = new BasebandStore();
        using var r = new BinaryReader(File.OpenRead(path));
        var magic = r.ReadBytes(4);
        if (System.Text.Encoding.ASCII.GetString(magic) != "EBB1") throw new InvalidDataException("not an EBB1 file");
        st.CarrierHz = r.ReadDouble();
        int bins = r.ReadInt32();
        if (bins != BinsPerSec) throw new InvalidDataException("unsupported bin rate");
        long recLen = 8 + 8L * bins;
        while (r.BaseStream.Length - r.BaseStream.Position >= recLen)
        {
            long utc = r.ReadInt64();
            var iq = new float[2 * bins];
            for (int i = 0; i < iq.Length; i++) iq[i] = r.ReadSingle();
            st._secs[utc] = iq;
        }
        return st;
    }
}
