using NAudio.Wave;

namespace OpticalBeaconRx.Core;

/// <summary>
/// Plays the received signal on Windows' default output, for listening. Write() never waits for the sound output,
/// so playback can't disturb reception. The two soundcards' clocks differ slightly: when the buffer runs dry or
/// gets too full it is re-centred (a short click, minutes to hours apart).
/// </summary>
public sealed class AudioMonitor : IWaveProvider, IDisposable
{
    readonly short[] _ring;
    readonly int _target;            // samples to collect before playing (again)
    int _head, _count;
    bool _filling = true;
    readonly object _lock = new();
    WaveOutEvent _out;

    public WaveFormat WaveFormat { get; }
    /// <summary>The output device failed or was removed.</summary>
    public event Action<Exception> Failed;
    /// <summary>Times the buffer ran dry or overflowed after playback had begun.</summary>
    public int Slips { get; private set; }

    volatile float _gain = 1;
    /// <summary>Playback level in dB relative to the input (peaks above full scale are clipped).</summary>
    public double GainDb { set => _gain = (float)Math.Pow(10, value / 20); }

    /// <param name="bufferSec">Playback delay: small for a soundcard, larger for a network stream that arrives in lumps.</param>
    /// <param name="device">-1 = Windows' default output.</param>
    public AudioMonitor(int rate, double bufferSec, int device = -1)
    {
        WaveFormat = new WaveFormat(rate, 16, 1);
        _target = (int)(rate * bufferSec);
        _ring = new short[_target * 4];
        _out = new WaveOutEvent { DeviceNumber = device, DesiredLatency = 150, NumberOfBuffers = 3 };
        try
        {
            _out.PlaybackStopped += (_, e) => { if (e.Exception != null) Failed?.Invoke(e.Exception); };
            _out.Init(this);
            _out.Play();
        }
        catch { _out.Dispose(); _out = null; throw; }
    }

    /// <summary>Add received samples (called from the capture thread).</summary>
    public void Write(float[] x, int n)
    {
        float gain = _gain;
        lock (_lock)
        {
            for (int i = 0; i < n; i++)
            {
                if (_count == _ring.Length)
                {
                    // too far behind: drop the oldest, back to the normal delay
                    int drop = _count - _target;
                    _head = (_head + drop) % _ring.Length; _count -= drop; Slips++;
                }
                float v = x[i] * gain;
                _ring[(_head + _count++) % _ring.Length] = float.IsFinite(v) ? (short)(Math.Clamp(v, -1f, 1f) * 32767) : (short)0;
            }
        }
    }

    int IWaveProvider.Read(byte[] buffer, int offset, int count)
    {
        int n = count / 2;
        lock (_lock)
        {
            if (_filling && _count >= _target) _filling = false;
            for (int i = 0; i < n; i++)
            {
                short s = 0;                                      // silence while (re)filling
                if (!_filling)
                {
                    if (_count > 0) { s = _ring[_head]; _head = (_head + 1) % _ring.Length; _count--; }
                    else { _filling = true; Slips++; }
                }
                buffer[offset + 2 * i] = (byte)s; buffer[offset + 2 * i + 1] = (byte)(s >> 8);
            }
        }
        return n * 2;
    }

    public void Dispose()
    {
        var o = _out; _out = null;
        Failed = null;
        try { o?.Dispose(); } catch { }
    }
}
