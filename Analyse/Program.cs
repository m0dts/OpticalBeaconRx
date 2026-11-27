using System.Numerics;
using OpticalBeaconRx.Core;

// Usage: Analyse <startUtc yyyy-MM-ddTHH:mm:ss> <code> <nchars> <symPeriod> <tRange> <tStep> <fRange> <fStep> <files...>
var startUtc = DateTime.SpecifyKind(DateTime.Parse(args[0]), DateTimeKind.Utc);
string code = args[1]; int nchars = int.Parse(args[2]);
double S = double.Parse(args[3]), tRange = double.Parse(args[4]), tStep = double.Parse(args[5]);
double fRange = double.Parse(args[6]), fStep = double.Parse(args[7]);

var store = new BasebandStore();
if (Directory.Exists(args[8]))
{
    var c0 = new EbNautCodec(code, nchars); double st0 = (startUtc - DateTime.UnixEpoch).TotalSeconds;
    store = BasebandStore.LoadFolder(args[8], st0 - tRange - 2, c0.Nsymbols * S + 2 * tRange + 4, double.Parse(args.Length > 9 ? args[9] : "2010"), Console.WriteLine);
}
else foreach (var f in args.Skip(8))
{
    var st = BasebandStore.Load(f);
    store.CarrierHz = st.CarrierHz;
    var sp = st.Span();
    for (long s = sp.first; s <= sp.last; s++)
    {
        var a = st.Symbols(s, 1, 1, 0, out int m);   // presence check only
    }
    // merge: re-save trick avoided; copy via reflection-free API
    var field = typeof(BasebandStore).GetField("_secs", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
    var src = (Dictionary<long, float[]>)field.GetValue(st);
    foreach (var kv in src) store.Put(kv.Key, kv.Value);
    Console.WriteLine($"{Path.GetFileName(f)}: {src.Count} s  {DateTime.UnixEpoch.AddSeconds(sp.first):HH:mm:ss}-{DateTime.UnixEpoch.AddSeconds(sp.last):HH:mm:ss}");
}

if (Environment.GetEnvironmentVariable("ZOOMTEST") is string zt)
{
    var spz = store.Span();
    foreach (int n in new[] { 4096, 8192, 16384 })
    {
        var db = store.ZoomSpectrum(spz.last, n, out double hz, out double pres);
        int jlo = (int)((BasebandStore.BinsPerSec / 2.0 - 2) / hz), jhi = (int)((BasebandStore.BinsPerSec / 2.0 + 2) / hz);
        int k = jlo; for (int j = jlo; j <= jhi; j++) if (db[j] > db[k]) k = j;
        // parabolic peak
        double d = 0.5 * (db[k - 1] - db[k + 1]) / (db[k - 1] - 2 * db[k] + db[k + 1]);
        double f = store.CarrierHz - BasebandStore.BinsPerSec / 2.0 + (k + d) * hz;
        var sorted = db.OrderBy(x => x).ToArray();
        Console.WriteLine($"zoom {n}: bin {hz * 1000:0.00} mHz, window ends {DateTime.UnixEpoch.AddSeconds(spz.last + 1):HH:mm:ss}, present {pres:P0}, peak {f:0.00000} Hz, {db[k] - sorted[n / 2]:0.0} dB above median");
    }
    return;
}
if (Environment.GetEnvironmentVariable("TRUNCTEST") is string tv)
{
    var cdc = new EbNautCodec(code, nchars);
    double st = (startUtc - DateTime.UnixEpoch).TotalSeconds, du = cdc.Nsymbols * S;
    var secs = (Dictionary<long, float[]>)typeof(BasebandStore).GetField("_secs", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).GetValue(store);
    var all = new Dictionary<long, float[]>(secs);
    double off = double.Parse(tv);
    foreach (double frac in new[] { 0.4, 0.5, 0.6, 0.7, 0.8, 0.9, 1.0 })
    {
        secs.Clear();
        foreach (var kv in all) if (kv.Key < st + frac * du) secs[kv.Key] = kv.Value;
        var r = cdc.Decode(store.Symbols(st, S, cdc.Nsymbols, off, out int miss));
        Console.WriteLine($"received {frac:P0} (missing {miss} s): '{r.Text}' ok={r.Success}{(r.Success ? $" Eb/N0 {r.EbN0dB:0.0} dB" : "")}");
    }
    return;
}
if (Environment.GetEnvironmentVariable("KNOWNMSG") is string km)
{
    var cdc = new EbNautCodec(code, nchars);
    double st = (startUtc - DateTime.UnixEpoch).TotalSeconds;
    var a = store.Symbols(st, S, cdc.Nsymbols, 0, out int miss);
    var c = cdc.EncodeSymbols(km);
    var d = new Complex[a.Length];                       // modulation removed: ideally a steady carrier
    for (int i = 0; i < a.Length; i++) d[i] = a[i] * c[i];
    Complex mean = Complex.Zero; foreach (var z in d) mean += z; mean /= d.Length;
    Console.WriteLine($"Known '{km}': {cdc.Nsymbols} symbols, missing {miss} s, decoder Eb/N0 {cdc.EstimateEbN0(a, km):0.0} dB");
    // per-block view: amplitude, phase and scatter of the demodulated carrier
    int blk = (int)Math.Round(60 / S);
    for (int b0 = 0; b0 < d.Length; b0 += blk)
    {
        var seg = d.Skip(b0).Take(blk).ToArray();
        Complex m = Complex.Zero; foreach (var z in seg) m += z; m /= seg.Length;
        double sc = seg.Sum(z => (z - m).Magnitude * (z - m).Magnitude) / Math.Max(1, seg.Length - 1);
        double magMean = seg.Average(z => z.Magnitude);
        Console.WriteLine($"  {DateTime.UnixEpoch.AddSeconds(st + b0 * S):HH:mm:ss}  coherent |mean| {m.Magnitude:0.000e0}  mean|z| {magMean:0.000e0}  phase {m.Phase * 180 / Math.PI,6:0}  S/N per symbol {10 * Math.Log10(m.Magnitude * m.Magnitude / sc),5:0.0} dB");
    }
    // whole-message: coherent vs non-coherent energy -> how much is lost to phase wander
    double coh = mean.Magnitude, inc = d.Average(z => z.Magnitude);
    double scat = d.Sum(z => (z - mean).Magnitude * (z - mean).Magnitude) / (d.Length - 1);
    Console.WriteLine($"Whole message: coherent/non-coherent amplitude {coh / inc:0.000} (1.000 = perfectly steady phase); per-symbol S/N {10 * Math.Log10(coh * coh / scat):0.0} dB -> {10 * Math.Log10(coh * coh / scat / S):0.0} dB in 1 Hz");
    return;
}
var codec = new EbNautCodec(code, nchars);
double start = (startUtc - DateTime.UnixEpoch).TotalSeconds;
double dur = codec.Nsymbols * S;
Console.WriteLine($"Message {startUtc:HH:mm:ss}-{startUtc.AddSeconds(dur):HH:mm:ss}, {codec.Nsymbols} symbols, LO {store.CarrierHz} Hz");

// coverage
var allSec = Enumerable.Range(0, (int)Math.Ceiling(dur)).Select(i => (long)start + i).ToList();
var have = allSec.Where(s => store.Symbols(s + 0.0, 1, 1, 0, out int m) != null && m == 0).ToList();
var gaps = allSec.Except(have).ToList();
Console.WriteLine($"Coverage: {have.Count}/{allSec.Count} s; missing: {(gaps.Count == 0 ? "none" : string.Join(",", Ranges(gaps)))}");

// carrier power per 30 s block (squared-phasor coherence) to see where the signal is
for (long b = (long)start - 60; b < (long)(start + dur) + 60; b += 30)
{
    if (store.MeasureOffset(b, b + 30, out double off, out double snr, out int used))
        Console.WriteLine($"  {DateTime.UnixEpoch.AddSeconds(b):HH:mm:ss} +30s  offset {off * 1000:+0.0;-0.0} mHz  squared S/N {snr:0} dB  ({used} s)  {(b >= start && b < start + dur ? "MSG" : "")}");
}

int nt = (int)Math.Round(tRange / tStep), nf = (int)Math.Round(fRange / fStep);
var cells = new List<(double dt, double df, double score)>();
for (int it = -nt; it <= nt; it++)
    for (int iF = -nf; iF <= nf; iF++)
    {
        double dt = it * tStep, df = iF * fStep;
        var a = store.Symbols(start + dt, S, codec.Nsymbols, df, out _);
        Complex s2 = 0; double p = 0;
        foreach (var z in a) { s2 += z * z; p += z.Magnitude * z.Magnitude; }
        cells.Add((dt, df, p > 0 ? s2.Magnitude / p : 0));
    }
double fine = Math.Min(fStep, 0.25 / dur);
if (fine < fStep)
    foreach (var c in cells.OrderByDescending(c => c.score).Take(5).ToList())
        for (double df = c.df - fStep; df <= c.df + fStep + 1e-12; df += fine)
        {
            var a = store.Symbols(start + c.dt, S, codec.Nsymbols, df, out _);
            Complex s2 = 0; double p = 0;
            foreach (var z in a) { s2 += z * z; p += z.Magnitude * z.Magnitude; }
            cells.Add((c.dt, df, p > 0 ? s2.Magnitude / p : 0));
        }
Console.WriteLine($"Screened {cells.Count} cells (fine step {fine * 1000:0.000} mHz). Top BPSK scores:");
foreach (var c in cells.OrderByDescending(c => c.score).Take(8))
    Console.WriteLine($"  dt {c.dt:+0.00;-0.00} s  df {c.df * 1000:+0.0;-0.0} mHz  score {c.score:0.000}");
var nom = cells.First(c => c.dt == 0 && c.df == 0);
Console.WriteLine($"  nominal (dt 0, df 0): score {nom.score:0.000}");

foreach (var c in cells.OrderByDescending(c => c.score).Take(40))
{
    var a = store.Symbols(start + c.dt, S, codec.Nsymbols, c.df, out _);
    var r = codec.Decode(a);
    if (r.Success) { Console.WriteLine($">>> DECODE '{r.Text}' at dt {c.dt:+0.00;-0.00} s df {c.df * 1000:+0.0;-0.0} mHz Eb/N0 {r.EbN0dB:0.0} dB"); }
}
Console.WriteLine("done");

static IEnumerable<string> Ranges(List<long> s)
{
    for (int i = 0; i < s.Count;)
    {
        int j = i; while (j + 1 < s.Count && s[j + 1] == s[j] + 1) j++;
        yield return $"{DateTime.UnixEpoch.AddSeconds(s[i]):HH:mm:ss}-{DateTime.UnixEpoch.AddSeconds(s[j]):HH:mm:ss}";
        i = j + 1;
    }
}
