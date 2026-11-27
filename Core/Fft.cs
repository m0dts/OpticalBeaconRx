namespace OpticalBeaconRx.Core;

/// <summary>Simple in-place radix-2 complex FFT with cached twiddles.</summary>
public sealed class Fft
{
    readonly int _n;
    readonly double[] _cos, _sin;
    readonly int[] _rev;

    public int Size => _n;

    public Fft(int n)
    {
        if (n < 2 || (n & (n - 1)) != 0) throw new ArgumentException("FFT size must be power of 2");
        _n = n;
        _cos = new double[n / 2]; _sin = new double[n / 2];
        for (int i = 0; i < n / 2; i++) { _cos[i] = Math.Cos(2 * Math.PI * i / n); _sin[i] = -Math.Sin(2 * Math.PI * i / n); }
        _rev = new int[n];
        int bits = (int)Math.Log2(n);
        for (int i = 0; i < n; i++)
        {
            int r = 0;
            for (int b = 0; b < bits; b++) if ((i & (1 << b)) != 0) r |= 1 << (bits - 1 - b);
            _rev[i] = r;
        }
    }

    public void Transform(double[] re, double[] im)
    {
        int n = _n;
        for (int i = 0; i < n; i++)
        {
            int j = _rev[i];
            if (j > i) { (re[i], re[j]) = (re[j], re[i]); (im[i], im[j]) = (im[j], im[i]); }
        }
        for (int size = 2; size <= n; size <<= 1)
        {
            int half = size >> 1, step = n / size;
            for (int i = 0; i < n; i += size)
                for (int j = 0, k = 0; j < half; j++, k += step)
                {
                    int a = i + j, b = a + half;
                    double tr = re[b] * _cos[k] - im[b] * _sin[k];
                    double ti = re[b] * _sin[k] + im[b] * _cos[k];
                    re[b] = re[a] - tr; im[b] = im[a] - ti;
                    re[a] += tr; im[a] += ti;
                }
        }
    }
}
