namespace OpticalBeaconRx.Core;

/// <summary>Carrier peak against the noise around it, measured on one spectrum line (dB per FFT bin).</summary>
public static class CarrierSnr
{
    /// <summary>
    /// Peak bin at the carrier over the mean noise power per bin (so the figure is for the FFT's bin width).
    /// Noise comes from up to 50 Hz either side; the carrier and its keying sidebands are left out, and so is anything
    /// that stands out of the noise (hum harmonics, other carriers) together with its skirts.
    /// </summary>
    public static bool Measure(float[] db, double hzPerBin, double startHz, double carrierHz,
                               out double snrDb, out double peakHz, out float peakDb)
    {
        snrDb = peakHz = double.NaN; peakDb = float.NaN;
        if (db == null || db.Length < 64 || !(hzPerBin > 0) || double.IsNaN(carrierHz)) return false;
        double c = (carrierHz - startHz) / hzPerBin;
        int ci = (int)Math.Round(c);
        if (ci < 0 || ci >= db.Length) return false;

        // the beacon sits on the carrier frequency: only look right next to it, so a nearby spur is not picked up
        int near = (int)Math.Max(3, Math.Ceiling(0.1 / hzPerBin));
        int pk = ci;
        for (int b = Math.Max(0, ci - near); b <= Math.Min(db.Length - 1, ci + near); b++) if (db[b] > db[pk]) pk = b;
        peakDb = db[pk]; peakHz = startHz + pk * hzPerBin;

        // at least 200 bins each side, but not the outer half of the span, where the decimation filter rolls off
        int half = (int)Math.Min(Math.Max(50 / hzPerBin, 200), db.Length / 4);
        int guard = (int)Math.Clamp(5 / hzPerBin, near + 5, Math.Max(near + 5, half / 4));
        var p = new List<double>(2 * half);
        for (int b = Math.Max(1, ci - half); b <= Math.Min(db.Length - 1, ci + half); b++)
            p.Add(Math.Abs(b - ci) <= guard ? double.NaN : Math.Pow(10, db[b] / 10));

        var sorted = p.Where(v => !double.IsNaN(v)).OrderBy(v => v).ToArray();
        if (sorted.Length < 30) return false;
        // Noise power per bin is exponentially distributed. The lower quartile hardly notices spurs: start there...
        double mean = sorted[sorted.Length / 4] / 0.28768;
        // ...then average every bin that looks like noise (below 5x the mean; 0.9661 corrects for the cut tail)
        for (int it = 0; it < 6; it++)
        {
            double sum = 0; int n = 0;
            for (int i = 0; i < p.Count; i++)
            {
                if (double.IsNaN(p[i]) || p[i] > 5 * mean) continue;
                bool skirt = false;
                for (int j = Math.Max(0, i - 3); j <= Math.Min(p.Count - 1, i + 3); j++) if (p[j] > 20 * mean) { skirt = true; break; }
                if (skirt) continue;
                sum += p[i]; n++;
            }
            if (n < 20) break;
            mean = sum / n / 0.9661;
        }
        if (!(mean > 1e-19)) return false;      // digital silence: no noise to compare with
        snrDb = peakDb - 10 * Math.Log10(mean);
        return true;
    }
}
