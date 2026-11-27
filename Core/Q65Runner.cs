using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;

namespace OpticalBeaconRx.Core;

/// <summary>
/// Q65 decoding through WSJT-X's jt9. Receives the UTC-locked resampled audio one second at a time,
/// decimates it to 12 kHz, collects each T/R period (aligned to UTC), writes it as a WAV file and
/// runs "jt9 -3" on it in the background.
/// </summary>
public sealed class Q65Runner
{
    public sealed record Decode(DateTime PeriodStartUtc, int SnrDb, double Dt, double FreqHz, string Message, string Quality);

    public string Jt9Path { get; set; } = @"C:\WSJT\wsjtx\bin\jt9.exe";
    public int PeriodSec { get; set; } = 300;
    public string SubMode { get; set; } = "A";
    public double FreqHz { get; set; } = 2010;
    public double TolHz { get; set; } = 50;
    public int Depth { get; set; } = 3;
    public string WorkDir { get; set; } = Path.Combine(Path.GetTempPath(), "OpticalBeaconRx_q65");
    public bool KeepWav { get; set; }
    public bool Enabled { get; set; }

    public event Action<string> Log;
    public event Action<DateTime, List<Decode>> Decoded;

    public const int OutRate = 12000;
    public long CurrentPeriodStart => _periodStart;
    public int SecondsCollected => _secondsFilled;
    public bool Busy => _busy > 0;

    // decimating low-pass FIR (cutoff ~4.8 kHz), state kept between seconds
    float[] _fir; int _decim; readonly List<float> _hist = new();
    float[] _buf; long _periodStart = long.MinValue; int _secondsFilled; long _lastSec = long.MinValue;
    int _busy;

    void Setup(int inRate)
    {
        _decim = inRate / OutRate;
        int taps = 16 * _decim + 1;
        double fc = 0.4 * OutRate / inRate;              // cutoff as a fraction of the input rate
        _fir = new float[taps];
        double sum = 0;
        for (int i = 0; i < taps; i++)
        {
            double n = i - (taps - 1) / 2.0;
            double sinc = n == 0 ? 2 * fc : Math.Sin(2 * Math.PI * fc * n) / (Math.PI * n);
            double w = 0.54 - 0.46 * Math.Cos(2 * Math.PI * i / (taps - 1));   // Hamming
            _fir[i] = (float)(sinc * w); sum += _fir[i];
        }
        for (int i = 0; i < taps; i++) _fir[i] /= (float)sum;
        _hist.Clear();
    }

    /// <summary>Called for each UTC second of resampled audio (exactly inRate samples). Audio thread.</summary>
    public void AddSecond(long utc, float[] samples, int inRate)
    {
        if (!Enabled) return;
        if (inRate % OutRate != 0) return;                  // 44.1 kHz can't be decimated to 12 kHz exactly
        if (_fir == null || _decim != inRate / OutRate) Setup(inRate);
        if (utc != _lastSec + 1) _hist.Clear();             // gap: restart the filter history
        _lastSec = utc;

        long ps = utc - ((utc % PeriodSec) + PeriodSec) % PeriodSec;
        if (ps != _periodStart)
        {
            if (_periodStart != long.MinValue && _secondsFilled > 0) Finish();   // period ended with missing seconds at its end
            _periodStart = ps; _secondsFilled = 0;
            _buf = new float[PeriodSec * OutRate];
        }

        // filter + decimate this second into its place in the period
        int taps = _fir.Length;
        var x = new float[_hist.Count + inRate];
        _hist.CopyTo(x); Array.Copy(samples, 0, x, _hist.Count, inRate);
        int off = (int)(utc - ps) * OutRate;
        // causal FIR over past samples only (fixed delay of (taps-1)/2 input samples, ~0.67 ms at 48 kHz),
        // so each second can be finished without waiting for the next one
        int h0 = _hist.Count;
        for (int k = 0; k < OutRate; k++)
        {
            int c = h0 + k * _decim;
            double acc = 0;
            for (int t = 0; t < taps; t++) { int j = c - t; if (j >= 0) acc += _fir[t] * x[j]; }
            _buf[off + k] = (float)acc;
        }
        _hist.Clear();
        for (int i = Math.Max(0, x.Length - (taps - 1)); i < x.Length; i++) _hist.Add(x[i]);
        _secondsFilled++;

        if (utc == ps + PeriodSec - 1) Finish();            // last second of the period
    }

    void Finish()
    {
        var buf = _buf; long ps = _periodStart; int filled = _secondsFilled;
        _buf = new float[PeriodSec * OutRate]; _secondsFilled = 0;
        if (filled < PeriodSec * 0.5) { Log?.Invoke($"Q65: period {Utc(ps):HH:mm} only {filled} s of audio - skipped"); return; }
        _ = Task.Run(() => RunDecode(buf, ps, filled));
    }

    static DateTime Utc(long s) => DateTime.UnixEpoch.AddSeconds(s);

    void RunDecode(float[] buf, long ps, int filled)
    {
        Interlocked.Increment(ref _busy);
        string wav = null;
        try
        {
            if (!File.Exists(Jt9Path)) { Log?.Invoke($"Q65: jt9 not found at {Jt9Path}"); return; }
            Directory.CreateDirectory(WorkDir);
            var t = Utc(ps);
            wav = Path.Combine(WorkDir, t.ToString("yyMMdd_HHmm", CultureInfo.InvariantCulture) + ".wav");
            WriteWav(wav, buf);
            var psi = new ProcessStartInfo(Jt9Path)
            {
                UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true,
                WorkingDirectory = WorkDir
            };
            foreach (var a in new[] { "-3", "-p", PeriodSec.ToString(), "-b", SubMode,
                                      "-f", FreqHz.ToString("0", CultureInfo.InvariantCulture), "-F", TolHz.ToString("0", CultureInfo.InvariantCulture),
                                      "-L", Math.Max(0, FreqHz - TolHz - 100).ToString("0", CultureInfo.InvariantCulture),
                                      "-H", (FreqHz + TolHz + 100).ToString("0", CultureInfo.InvariantCulture),
                                      "-d", Depth.ToString(), "-a", WorkDir, "-t", WorkDir, wav })
                psi.ArgumentList.Add(a);
            var sw = Stopwatch.StartNew();
            using var p = Process.Start(psi);
            string outText = p.StandardOutput.ReadToEnd();
            p.WaitForExit(600_000);
            var list = Parse(outText, t);
            Log?.Invoke($"Q65: {t:HH:mm} period ({filled} s audio) decoded in {sw.Elapsed.TotalSeconds:0} s: {list.Count} message(s)");
            Decoded?.Invoke(t, list);
        }
        catch (Exception ex) { Log?.Invoke("Q65 decode error: " + ex.Message); }
        finally
        {
            if (!KeepWav && wav != null) try { File.Delete(wav); } catch { }
            Interlocked.Decrement(ref _busy);
        }
    }

    // jt9 output line, e.g. "2150 -25  0.0 2010 :  M0ABC G4XYZ IO94     q0"
    static readonly Regex Line = new(@"^\s*(\d{4,6})\s+(-?\d+)\s+(-?\d+\.\d)\s+(\d+)\s+:\s+(.*?)\s+(q\d+\S*)?\s*$");

    public static List<Decode> Parse(string output, DateTime periodStart)
    {
        var res = new List<Decode>();
        foreach (var raw in output.Split('\n'))
        {
            var m = Line.Match(raw.TrimEnd('\r'));
            if (!m.Success) continue;
            res.Add(new Decode(periodStart, int.Parse(m.Groups[2].Value), double.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture),
                               double.Parse(m.Groups[4].Value, CultureInfo.InvariantCulture), m.Groups[5].Value.Trim(), m.Groups[6].Value));
        }
        return res;
    }

    /// <summary>Mono 16-bit 12 kHz WAV, normalised to a comfortable level (jt9 expects integer samples).</summary>
    static void WriteWav(string path, float[] x)
    {
        double ss = 0; int n = 0;
        foreach (var v in x) if (v != 0) { ss += v * v; n++; }
        double rms = n > 0 ? Math.Sqrt(ss / n) : 0;
        double g = rms > 0 ? 3000 / rms : 1;               // ~3000 LSB RMS: plenty of headroom, no quantisation loss
        using var w = new BinaryWriter(File.Create(path));
        int bytes = x.Length * 2;
        w.Write("RIFF"u8.ToArray()); w.Write(36 + bytes); w.Write("WAVE"u8.ToArray());
        w.Write("fmt "u8.ToArray()); w.Write(16); w.Write((short)1); w.Write((short)1);
        w.Write(OutRate); w.Write(OutRate * 2); w.Write((short)2); w.Write((short)16);
        w.Write("data"u8.ToArray()); w.Write(bytes);
        foreach (var v in x) w.Write((short)Math.Clamp(Math.Round(v * g), -32767, 32767));
    }
}
