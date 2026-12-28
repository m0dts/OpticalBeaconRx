namespace OpticalBeaconRx.Core;

/// <summary>
/// Long-period spectrum of recorded complex baseband (like vtnspec): either one coherent FFT over the whole
/// period, or Hann-windowed, 50 %-overlapped segments with their power averaged.
/// Optionally mixed to a centre frequency, low-pass filtered and decimated first (narrower span, so much
/// longer periods and faster). Missing seconds are zero (coherent) or skip a segment (averaged).
/// </summary>
public sealed class LongSpectrum
{
    public const int MaxCoherent = 1 << 24;            // FFT points

    public double CarrierHz;          // LO of the recording
    public double CentreHz;           // centre of the spectrum (= LO unless mixed)
    public double SampleRate;         // after decimation
    public int Decimation;
    public double HzPerBin;
    public float[] Db;                // power in dB, bin 0 = CentreHz - SampleRate/2
    public int Averages;              // segments averaged (1 = coherent)
    public long StartUtc, EndUtc;     // period analysed [start, end)
    public int SecondsPresent, SecondsTotal;
    public bool Coherent;
    public double WindowSec;          // length of each FFT window (real resolution ~ 1.5 / WindowSec Hz)

    /// <summary>Usable half-width (Hz) around CentreHz: the decimation filter rolls off beyond it.</summary>
    public double UsableHalfSpan => Decimation > 1 ? 0.4 * SampleRate : 0.49 * SampleRate;

    public double FreqOf(int bin) => CentreHz + (bin - Db.Length / 2) * HzPerBin;
    public int BinOf(double hz) => (int)Math.Round((hz - CentreHz) / HzPerBin) + Db.Length / 2;

    public static int NextPow2(long n) { int p = 2; while (p < n) p <<= 1; return p; }

    /// <summary>
    /// resHz: bin width for averaged mode (rounded to a power-of-2 FFT size).
    /// decim: 1, 10, 100, 1000 (output rate 100/decim samples/s, span +/- 40 % of that).
    /// </summary>
    public static LongSpectrum Compute(BasebandStore st, long s0, long s1, bool coherent, double resHz,
                                       int decim, double centreHz, Action<double> progress, CancellationToken ct)
    {
        const int B = BasebandStore.BinsPerSec;
        long len = (s1 - s0) * B;
        if (decim < 1) decim = 1;
        if (len < 16L * decim) throw new ArgumentException("Period too short for this span.");
        var r = new LongSpectrum
        {
            CarrierHz = st.CarrierHz, CentreHz = decim > 1 ? centreHz : st.CarrierHz, Decimation = decim,
            SampleRate = B / (double)decim, StartUtc = s0, EndUtc = s1, SecondsTotal = (int)(s1 - s0), Coherent = coherent
        };

        // samples at 100/s, mixed to the centre, with the seconds present
        var re = new float[len]; var im = new float[len];
        var have = new bool[s1 - s0];
        double df = r.CentreHz - st.CarrierHz;
        for (long s = s0; s < s1; s++)
        {
            var iq = st.Get(s);
            if (iq == null) continue;
            have[s - s0] = true; r.SecondsPresent++;
            long o = (s - s0) * B;
            for (int k = 0; k < B; k++)
            {
                float x = iq[2 * k], y = iq[2 * k + 1];
                if (df != 0)
                {
                    // phase referenced to UTC, so results don't depend on the period chosen
                    double ph = -2 * Math.PI * df * (s + (k + 0.5) / B);
                    ph %= 2 * Math.PI;
                    double c = Math.Cos(ph), sn = Math.Sin(ph);
                    (x, y) = ((float)(x * c - y * sn), (float)(x * sn + y * c));
                }
                re[o + k] = x; im[o + k] = y;
            }
        }
        if (r.SecondsPresent == 0) throw new InvalidOperationException("No recorded data in that period.");
        ct.ThrowIfCancellationRequested();
        progress?.Invoke(0.1);

        // low-pass FIR (Blackman-windowed sinc, passband 0.8 x output Nyquist) and decimate
        bool[] okS;   // per output sample: its second was present
        if (decim > 1)
        {
            int L = 16 * decim + 1, h2 = L / 2;
            var h = new double[L];
            double fc = 0.4 / decim, sum = 0;
            for (int i = 0; i < L; i++)
            {
                double t = i - h2;
                double sinc = t == 0 ? 2 * fc : Math.Sin(2 * Math.PI * fc * t) / (Math.PI * t);
                double w = 0.42 - 0.5 * Math.Cos(2 * Math.PI * i / (L - 1)) + 0.08 * Math.Cos(4 * Math.PI * i / (L - 1));
                h[i] = sinc * w; sum += h[i];
            }
            for (int i = 0; i < L; i++) h[i] /= sum;
            long m = len / decim;
            var dr = new float[m]; var di = new float[m];
            okS = new bool[m];
            for (long j = 0; j < m; j++)
            {
                long c = j * decim + decim / 2;
                okS[j] = have[c / B];
                double ar = 0, ai = 0;
                long i0 = c - h2;
                int k0 = (int)Math.Max(0, -i0), k1 = (int)Math.Min(L, len - i0);
                for (int k = k0; k < k1; k++) { ar += re[i0 + k] * h[k]; ai += im[i0 + k] * h[k]; }
                dr[j] = (float)ar; di[j] = (float)ai;
                if ((j & 0xFFFF) == 0) { ct.ThrowIfCancellationRequested(); progress?.Invoke(0.1 + 0.4 * j / m); }
            }
            re = dr; im = di; len = m;
        }
        else
        {
            okS = new bool[len];
            for (long j = 0; j < len; j++) okS[j] = have[j / B];
        }
        double fs = r.SampleRate;

        if (coherent)
        {
            if (len > MaxCoherent) throw new ArgumentException($"Too long for one coherent FFT at this span (max {MaxCoherent / fs / 3600.0:0.#} h). Use a narrower span or Averaged.");
            int n = NextPow2(len);
            var xr = new double[n]; var xi = new double[n];
            for (long i = 0; i < len; i++)
            {
                double w = 0.5 - 0.5 * Math.Cos(2 * Math.PI * (i + 0.5) / len);
                xr[i] = re[i] * w; xi[i] = im[i] * w;
            }
            progress?.Invoke(0.6);
            new Fft(n).Transform(xr, xi);
            ct.ThrowIfCancellationRequested();
            r.HzPerBin = fs / n;
            r.Db = ToDb(xr, xi, n, 1.0 / ((double)len * len));
            r.Averages = 1;
            r.WindowSec = len / fs;
        }
        else
        {
            int n = NextPow2((long)Math.Ceiling(fs / resHz));
            if (n > len) n = NextPow2(len) / 2;
            if (n < 16) n = 16;
            int hop = n / 2;
            var win = new double[n];
            for (int i = 0; i < n; i++) win[i] = 0.5 - 0.5 * Math.Cos(2 * Math.PI * (i + 0.5) / n);
            var fft = new Fft(n);
            var acc = new double[n];
            var xr = new double[n]; var xi = new double[n];
            int count = 0;
            long segs = (len - n) / hop + 1;
            for (long seg = 0; seg < segs; seg++)
            {
                ct.ThrowIfCancellationRequested();
                long o = seg * hop;
                int miss = 0;                                   // skip segments with more than 10 % missing
                for (int i = 0; i < n; i++) if (!okS[o + i]) miss++;
                if (miss > 0.1 * n) continue;
                for (int i = 0; i < n; i++) { xr[i] = re[o + i] * win[i]; xi[i] = im[o + i] * win[i]; }
                fft.Transform(xr, xi);
                for (int k = 0; k < n; k++) acc[k] += xr[k] * xr[k] + xi[k] * xi[k];
                count++;
                if ((seg & 63) == 0) progress?.Invoke(0.5 + 0.5 * seg / segs);
            }
            if (count == 0) throw new InvalidOperationException("No segment has enough data. Use a coarser resolution or a period with fewer gaps.");
            r.HzPerBin = fs / n;
            r.Db = ToDb(acc, null, n, 1.0 / ((double)n * n * count));
            r.Averages = count;
            r.WindowSec = n / fs;
        }
        progress?.Invoke(1);
        return r;
    }

    // b == null: a already holds power
    static float[] ToDb(double[] a, double[] b, int n, double norm)
    {
        var db = new float[n];
        for (int j = 0; j < n; j++)
        {
            int k = (j + n / 2) % n;    // fftshift
            double p = b == null ? a[k] : a[k] * a[k] + b[k] * b[k];
            db[j] = (float)(10 * Math.Log10(p * norm + 1e-30));
        }
        return db;
    }

    /// <summary>
    /// Strongest bin within [f0, f1], its frequency (parabolic interpolation), and its S/N against the noise
    /// level in that range (median, corrected to a mean for a single coherent FFT), per bin and in 1 Hz.
    /// </summary>
    public (double hz, double db, double snrBin, double snr1Hz) Peak(double f0, double f1)
    {
        // keep out of the band edges: filter roll-off / alias artefacts
        int lo = Math.Clamp(BinOf(CentreHz - UsableHalfSpan), 0, Db.Length - 1);
        int hi = Math.Clamp(BinOf(CentreHz + UsableHalfSpan), 0, Db.Length - 1);
        int a = Math.Clamp(BinOf(f0), lo, hi), b = Math.Clamp(BinOf(f1), lo, hi);
        if (b <= a) b = Math.Min(hi, a + 1);
        int best = a;
        for (int i = a; i <= b; i++) if (Db[i] > Db[best]) best = i;
        double d = 0;
        if (best > 0 && best < Db.Length - 1)
        {
            double y0 = Db[best - 1], y1 = Db[best], y2 = Db[best + 1], den = y0 - 2 * y1 + y2;
            if (den < 0) d = Math.Clamp(0.5 * (y0 - y2) / den, -0.5, 0.5);
        }
        var lin = new List<double>(b - a + 1);
        for (int i = a; i <= b; i++) if (Math.Abs(i - best) > 8) lin.Add(Math.Pow(10, Db[i] / 10));
        if (lin.Count < 8) for (int i = lo; i <= hi; i += Math.Max(1, (hi - lo) / 4096)) if (Math.Abs(i - best) > 8) lin.Add(Math.Pow(10, Db[i] / 10));
        if (lin.Count < 8)
        {
            // very few bins in all (narrow span at a coarse resolution): leave out only the peak's own main lobe
            int lobe = (int)Math.Ceiling(2 / (WindowSec * HzPerBin) - 1e-6);
            lin.Clear();
            for (int i = lo; i <= hi; i++) if (Math.Abs(i - best) > lobe) lin.Add(Math.Pow(10, Db[i] / 10));
        }
        if (lin.Count == 0) return (FreqOf(best) + d * HzPerBin, Db[best], double.NaN, double.NaN);
        lin.Sort();
        double noise = lin[lin.Count / 2] / (Averages == 1 ? Math.Log(2) : 1);   // median -> mean
        // the peak bin holds tone + noise: subtract the noise
        double ratio = Math.Pow(10, Db[best] / 10) / noise - 1;
        double snrBin = 10 * Math.Log10(Math.Max(ratio, 1e-3));
        // Hann over a window of T s: tone/noise in the peak bin = (S/N0) * T / 1.5 (zero padding changes neither)
        double snr1Hz = snrBin + 10 * Math.Log10(1.5 / WindowSec);
        return (FreqOf(best) + d * HzPerBin, Db[best], snrBin, snr1Hz);
    }
}
