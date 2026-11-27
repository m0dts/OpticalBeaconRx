namespace OpticalBeaconRx.Core;

/// <summary>
/// Audio processing: PPS detection on the right channel, UTC labelling from NMEA,
/// resampling the left channel to an exact rate locked to UTC, mixing to complex
/// baseband for the decoder, optional recording, and spectrum averaging.
/// All Feed() calls must come from one thread.
/// </summary>
public sealed class Receiver
{
    public Receiver(double nominalRate, NmeaReader nmea)
    {
        NominalRate = nominalRate;
        OutRate = (int)Math.Round(nominalRate);
        _rateEst = nominalRate;
        _nmea = nmea;
    }

    // ---------- configuration ----------
    public double NominalRate { get; }
    public int OutRate { get; }
    public BasebandStore Store { get; } = new();
    public int LabelOffset { get; set; }            // manual +/- seconds adjustment
    public bool AllowPcClockFallback { get; set; } = true;
    public double RetainHours { get; set; } = 24;
    public bool PpsInvert { get; set; }
    /// <summary>Optional Q65 decoder fed with each UTC-locked second of resampled audio.</summary>
    public Q65Runner Q65 { get; set; }
    public bool PpsAutoPolarity { get; set; } = true;
    public bool SwapChannels { get; set; }                  // PPS on left, signal on right
    public double PpsMinLevel { get; set; } = 0.003;        // minimum spike amplitude (full scale = 1)
    public bool PpsNegative { get; private set; }
    public float LevelL { get; private set; }
    public float LevelR { get; private set; }
    public bool ChannelsIdentical { get; private set; }     // mono input: right is a copy of left

    float _lvlL, _lvlR, _diffLR; long _lvlCount;
    double _posPeak, _negPeak;
    readonly List<double> _dbgPpm = new();
    public bool DebugPps { get; set; } = true;
    long _spikeHold, _lastSpikeIdx = -1; int _lastSpikeSign;
    readonly object _scopeLock = new();
    float[] _scope; int _scopePos;
    // triggered display: a frame of the ring captured with each accepted PPS edge at 10% from the left
    float[] _trigFrame; double _trigFrameAge = double.MaxValue;
    readonly Queue<double> _trigPending = new(); int _scopeDelay; long _scopeLastTrig = -1;
    public const double PulsePreSec = 0.002, PulsePostSec = 0.010;
    /// <summary>Recent pulses, oldest first: samples from PulsePreSec before the edge; Frac = edge position after sample 0 - pre (0..1).</summary>
    readonly List<(float[] s, double frac)> _pulses = new();
    public double ScopePreFraction => 0.1;

    /// <summary>Min/max envelope of 1.25 s of the PPS channel, oldest first. Triggered = a frame aligned to the last PPS edge
    /// (edge at ScopePreFraction of the width), otherwise the free-running last 1.25 s.</summary>
    public (float[] min, float[] max, bool triggered) GetScope(int buckets)
    {
        lock (_scopeLock)
        {
            if (_scope == null) return (null, null, false);
            int N = _scope.Length;
            bool trig = _trigFrame != null && _trigFrame.Length == N && _total - _scopeLastTrig < 3 * NominalRate;
            var src = trig ? _trigFrame : _scope; int start = trig ? 0 : _scopePos;
            var mn = new float[buckets]; var mx = new float[buckets];
            for (int b = 0; b < buckets; b++)
            {
                int i0 = (int)((long)b * N / buckets), i1 = Math.Max(i0 + 1, (int)((long)(b + 1) * N / buckets));
                float lo = float.MaxValue, hi = float.MinValue;
                for (int i = i0; i < i1; i++)
                {
                    float v = src[(start + i) % N];
                    if (v < lo) lo = v; if (v > hi) hi = v;
                }
                mn[b] = lo; mx[b] = hi;
            }
            return (mn, mx, trig);
        }
    }

    /// <summary>Copies of the last few pulses (see PulsePreSec/PulsePostSec), oldest first.</summary>
    public List<(float[] s, double frac)> GetPulses() { lock (_scopeLock) return new(_pulses); }

    void ScopeCapture(long absEnd)
    {
        // absEnd = absolute index just after the newest ring sample
        int N = _scope.Length;
        double t = _trigPending.Peek();
        long first = (long)Math.Floor(t) - (long)(ScopePreFraction * N);
        if (absEnd < first + N) return;           // not enough after the edge yet
        _trigPending.Dequeue();
        long oldest = absEnd - N;                  // ring index _scopePos holds this absolute sample
        if (first < oldest) return;                // fell out of the ring (shouldn't happen)
        _trigFrame ??= new float[N]; if (_trigFrame.Length != N) _trigFrame = new float[N];
        for (int i = 0; i < N; i++) _trigFrame[i] = _scope[(int)((_scopePos + (first - oldest) + i) % N)];
        _scopeLastTrig = absEnd;
        int pre = (int)Math.Ceiling(PulsePreSec * NominalRate), len = pre + (int)Math.Ceiling(PulsePostSec * NominalRate);
        long p0 = (long)Math.Floor(t) - pre;
        var s = new float[len];
        for (int i = 0; i < len; i++) s[i] = _scope[(int)((_scopePos + (p0 - oldest) + i) % N)];
        _pulses.Add((s, t - Math.Floor(t)));
        if (_pulses.Count > 8) _pulses.RemoveAt(0);
    }
    public Func<double> Clock { get; set; } = () => NmeaReader.Now;

    double _carrier = 8270;
    public double CarrierHz
    {
        get => _carrier;
        set { lock (_cfgLock) { _carrier = value; Store.Clear(); Store.CarrierHz = value; _reopenBaseband = true; DecReset(); } }
    }

    // recording
    public string RecordDir { get; set; } = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
    public bool RecordWav { get; set; }
    public bool RecordBaseband { get; set; }
    public int BasebandSlotSec { get; set; } = 900;          // baseband files aligned to UTC slots
    public string BasebandFile { get; private set; }
    public long BasebandSlotStart { get; private set; }
    public long BasebandLastUtc { get; private set; }
    public bool BasebandRecording => _bb != null;

    // spectrum
    public int FftSize { get; set; } = 16384;
    public double SpectrumOverlap { get; set; } = 0.5;   // fraction of each FFT shared with the next (0 .. 0.95)
    public event Action<float[], double> SpectrumLine;   // power dB per bin, Hz per bin
    public event Action<string> Log;

    // ---------- status ----------
    public double MeasuredRate => _fitRate > 0 ? _fitRate : _rateEst;
    public double EdgeJitterUs { get; private set; } = double.NaN;   // RMS residual of edges about the fitted line
    public int RateFitSeconds { get; private set; }

    // history of accepted edges (sample position, seconds count) for a least-squares rate fit
    readonly List<(double e, long sec)> _edgeHist = new();
    long _histSec; double _fitRate;

    void AddEdgeHistory(double e, int nsec)
    {
        _histSec += nsec;
        _edgeHist.Add((e, _histSec));
        long first = _histSec - 60;
        _edgeHist.RemoveAll(h => h.sec < first);
        int n = _edgeHist.Count;
        RateFitSeconds = n > 1 ? (int)(_edgeHist[^1].sec - _edgeHist[0].sec) : 0;
        if (n < 3) return;
        double mx = 0, my = 0;
        foreach (var h in _edgeHist) { mx += h.sec; my += h.e; }
        mx /= n; my /= n;
        double sxx = 0, sxy = 0;
        foreach (var h in _edgeHist) { sxx += (h.sec - mx) * (h.sec - mx); sxy += (h.sec - mx) * (h.e - my); }
        double slope = sxy / sxx;
        double res = 0;
        foreach (var h in _edgeHist) { double d = h.e - (my + slope * (h.sec - mx)); res += d * d; }
        _fitRate = slope;
        EdgeJitterUs = Math.Sqrt(res / (n - 2)) / slope * 1e6;
    }

    void ResetEdgeHistory() { _edgeHist.Clear(); _histSec = 0; _fitRate = 0; EdgeJitterUs = double.NaN; RateFitSeconds = 0; }
    public bool PpsLocked => _lastEdge.HasValue && _lastLabel.HasValue;
    public long LastLabel => _lastLabel ?? 0;
    public int PpsCount { get; private set; }
    public double NmeaPhase { get; private set; } = double.NaN; // seconds from PPS edge to NMEA arrival (mod 1)
    public double LabelMinusPc { get; private set; } = double.NaN;
    public string TimeSource { get; private set; } = "none";
    public double PpsLevel => _peak;
    public string RecordingFile => _wav?.Path;

    // ---------- internal state ----------
    readonly NmeaReader _nmea;
    readonly object _cfgLock = new();
    long _total;                                  // absolute index of next input sample
    readonly List<float> _buf = new();            // left channel samples from _bufBase
    long _bufBase;

    double _mean, _peak, _prevV;
    long _armAt;
    double? _lastEdge; long? _lastLabel;
    double _rateEst;
    int _mismatch;
    readonly Queue<(double e0, double e1, int nsec, long utc0)> _segments = new();

    WavFloatWriter _wav; BinaryWriter _bb; long _lastWritten = long.MinValue; bool _reopenBaseband;

    // spectrum state
    double[] _specBuf, _specRe, _specIm, _win; int _specFill; Fft _fft;
    long _specLines, _specSinceLine; int _specNeed = 1;
    /// <summary>Progress (0..1) towards the next spectrum line.</summary>
    public double SpectrumProgress => Math.Clamp(_specSinceLine / (double)Math.Max(1, _specNeed), 0, 1);

    public void Feed(float[] left, float[] right, int n, double nowSw)
    {
        if (SwapChannels) (left, right) = (right, left);
        long blockStart = _total;
        lock (_scopeLock)
        {
            if (_scope == null || _scope.Length != (int)(1.25 * NominalRate)) { _scope = new float[(int)(1.25 * NominalRate)]; _scopePos = 0; }
            _scopeDelay = PpsHighPass ? CxDelay : 0;
            for (int i = 0; i < n; i++)
            {
                _buf.Add(left[i]);
                float r = right[i];
                float rf = PpsHighPass ? (float)CancelStep(r, left[i]) : r;   // what the PPS detector sees
                _scope[_scopePos] = rf; if (++_scopePos == _scope.Length) _scopePos = 0;
                float al = Math.Abs(left[i]), ar = Math.Abs(r);
                if (al > _lvlL) _lvlL = al;
                if (ar > _lvlR) _lvlR = ar;
                _diffLR = Math.Max(_diffLR, Math.Abs(left[i] - r));
                if (!NoPps && !StreamTimed) DetectPps(rf, blockStart + i - (PpsHighPass ? CxDelay : 0), nowSw, blockStart + n);
                if (_trigPending.Count > 0) ScopeCapture(blockStart + i + 1);
            }
            if (StreamTimed) StreamEdges(blockStart, n, nowSw);
            else if (NoPps) SyntheticEdges(blockStart + n, nowSw);
        }
        _total += n;
        _lvlCount += n;
        if (_lvlCount >= NominalRate)
        {
            LevelL = _lvlL; LevelR = _lvlR;
            ChannelsIdentical = _lvlL > 1e-4 && _diffLR < 1e-3 * Math.Max(_lvlL, 1e-6) + 1e-5;
            _lvlL = _lvlR = 0; _diffLR = 0; _lvlCount = 0;
        }

        Spectrum(left, n);
        if (_decD > 1)
        {
            // Decimated spectrum on the LIVE audio (steady line rate, no PPS-smoothing delay). The LO step uses the
            // PPS-measured sample rate, so frequencies are as accurate as the rate fit (~0.1 ppm: well under 1 mHz).
            double carrier; lock (_cfgLock) carrier = _decLo > 0 ? _decLo : _carrier;
            double rate = MeasuredRate;
            double inc = 2 * Math.PI * carrier / rate;
            for (int i = 0; i < n; i++)
            {
                double c = Math.Cos(_loPh), sn = Math.Sin(_loPh);
                DecAdd(left[i] * c, -left[i] * sn, rate, carrier);
                _loPh += inc; if (_loPh > Math.PI) _loPh -= 2 * Math.PI;
            }
        }

        DrainSegments();

        // PPS lost?
        if (_lastEdge.HasValue && _total - _lastEdge.Value > 3.5 * _rateEst)
        {
            Log?.Invoke("PPS lost");
            _learnCount = 0; _ampEma = 0; _lastAcceptIdx = -1; ResetTemplate();
            FlushRun();
            _lastEdge = null; _lastLabel = null; _segments.Clear();
            CloseFiles(); ResetEdgeHistory();
        }
        if (!_lastEdge.HasValue && _buf.Count > 4 * NominalRate) TrimBuffer(_total - (long)(2 * NominalRate));
    }

    // process segments once enough samples beyond the end edge are available
    void DrainSegments()
    {
        while (_segments.Count > 0 && _bufBase + _buf.Count > _segments.Peek().e1 + 8)
        {
            var s = _segments.Dequeue();
            ProcessSegment(s.e0, s.e1, s.nsec, s.utc0);
            TrimBuffer((long)Math.Floor(s.e1) - 8);
        }
    }

    // ---------- PPS smoothing ----------
    // Each second is placed using a straight-line fit through the edges within +/- SmoothSeconds,
    // which averages out edge-measurement noise and short-term soundcard clock jitter.
    public int SmoothSeconds { get; set; } = 15;
    readonly List<(double e, long label)> _run = new();
    int _runNext;   // index in _run of the next edge whose following second is not yet queued

    void StartRun(double e, long? label)
    {
        _run.Clear(); _runNext = 0;
        if (label.HasValue) _run.Add((e, label.Value));
    }

    void FlushRun()
    {
        ProcessRun(true);
        DrainSegments();
        _run.Clear(); _runNext = 0;
    }

    void ProcessRun(bool flush)
    {
        int W = Math.Max(0, SmoothSeconds);
        while (_runNext + 1 < _run.Count && (flush || _runNext + 1 + W < _run.Count))
        {
            var a = _run[_runNext]; var b = _run[_runNext + 1];
            int nsec = (int)(b.label - a.label);
            if (nsec >= 1 && nsec <= 3)
                _segments.Enqueue((SmoothEdge(_runNext, W), SmoothEdge(_runNext + 1, W), nsec, a.label));
            _runNext++;
        }
        int drop = _runNext - W - 1;
        if (drop > 0) { _run.RemoveRange(0, drop); _runNext -= drop; }
    }

    double SmoothEdge(int j, int W)
    {
        if (W == 0) return _run[j].e;
        long lj = _run[j].label;
        double n = 0, sx = 0, sy = 0, sxx = 0, sxy = 0;
        foreach (var p in _run)
        {
            long dx = p.label - lj;
            if (dx < -W || dx > W) continue;
            double y = p.e - _run[j].e;
            n++; sx += dx; sy += y; sxx += dx * dx; sxy += dx * y;
        }
        if (n < 3) return _run[j].e;
        double den = n * sxx - sx * sx;
        if (Math.Abs(den) < 1e-9) return _run[j].e;
        double slope = (n * sxy - sx * sy) / den;
        double icept = (sy - slope * sx) / n;
        return _run[j].e + icept;
    }

    void TrimBuffer(long keepFrom)
    {
        int drop = (int)Math.Min(_buf.Count, Math.Max(0, keepFrom - _bufBase));
        if (drop > 0) { _buf.RemoveRange(0, drop); _bufBase += drop; }
    }

    // spike-capture window: after the first threshold crossing following 0.5 s of quiet, collect
    // 30 ms of samples and time the pulse from the peak of the largest excursion in that window.
    readonly List<double> _ppsWin = new();
    long _winStart = -1, _winEnd = -1;
    double _prevRaw;
    int _learnSign, _learnCount;
    double _ampEma; long _lastAcceptIdx = -1;
    int _badEdges;
    public double GlitchSamples { get; set; } = 12;   // once locked, edges further than this from the fit are ignored
    public double SpikeAmplitude => _ampEma;
    public bool PolarityLearned => _learnCount >= 3;

    void DetectPps(float x, long idx, double nowSw, long blockEnd)
    {
        _mean += (x - _mean) * 2e-4;
        double raw = x - _mean;
        double decay = 1 - 1.0 / (10 * NominalRate);
        _posPeak = Math.Max(_posPeak * decay, raw);
        _negPeak = Math.Max(_negPeak * decay, -raw);
        double v;
        if (PpsInvert) { v = -raw; _peak = _negPeak; }
        else if (PpsAutoPolarity && _learnCount >= 3) { v = _learnSign * raw; _peak = _learnSign < 0 ? _negPeak : _posPeak; }   // learned leading-edge polarity
        else if (PpsAutoPolarity) { v = Math.Abs(raw); _peak = Math.Max(_posPeak, _negPeak); }
        else { v = raw; _peak = _posPeak; }

        if (_winEnd >= 0)
        {
            _ppsWin.Add(raw);
            if (idx >= _winEnd) FinishWindow(nowSw, blockEnd);
            _prevV = v; _prevRaw = raw;
            return;
        }

        double thr = 0.5 * _peak;
        bool armed = _peak > PpsMinLevel;
        if (PpsAutoPolarity && _learnCount >= 3 && _ampEma > 0)
        {
            thr = Math.Max(PpsMinLevel, 0.4 * _ampEma);
            if (_lastAcceptIdx >= 0 && idx - _lastAcceptIdx > 1.3 * NominalRate) thr = Math.Max(PpsMinLevel, 0.2 * _ampEma);
            armed = true;
        }
        if (armed && idx >= _spikeHold && _prevV < thr && v >= thr)
        {
            _spikeHold = idx + (long)(0.02 * NominalRate);
            // Only the first spike after at least 0.5 s of quiet starts a pulse; trailing edges and
            // ringing within 0.5 s of any spike are ignored. (Pulse width must be < 0.5 s.)
            bool quiet = _lastSpikeIdx < 0 || idx - _lastSpikeIdx >= 0.5 * NominalRate;
            _lastSpikeIdx = idx;
            if (quiet)
            {
                _ppsWin.Clear();
                int pre = _preCount;              // pre-trigger history for finding the 50% point
                for (int k = pre; k >= 1; k--) _ppsWin.Add(_pre[(_prePos - k + PreLen) % PreLen]);
                _ppsWin.Add(raw);
                _winStart = idx - pre;
                _winEnd = idx + (long)(0.03 * NominalRate);
            }
        }
        _prevV = v; _prevRaw = raw;
        _pre[_prePos] = raw; _prePos = (_prePos + 1) % PreLen; if (_preCount < PreLen) _preCount++;
    }

    const int PreLen = 64;
    readonly double[] _pre = new double[PreLen];
    int _prePos, _preCount;

    // ---- Decimated complex spectrum ----
    // The live audio, mixed down around the carrier/LO using the PPS-measured sample rate,
    // averaged in groups of D samples (two cascaded boxcars) and FFT'd as complex data: span = OutRate/D centred
    // on the LO. One line per FFT, advancing by N*(1-overlap) decimated samples.
    int _decD = 1, _decN = 8192;
    public int Decimation { get => _decD; set { if (value != _decD) { _decD = Math.Max(1, value); DecReset(); } } }
    public int DecFftSize { get => _decN; set { if (value != _decN) { _decN = value; DecReset(); } } }
    /// <summary>Power in dB per bin from (LO - span/2) upwards, Hz per bin, frequency of bin 0.</summary>
    public event Action<float[], double, double> DecimatedLine;
    public double DecProgress => _dNeed > 0 ? Math.Clamp(_dSince / (double)_dNeed, 0, 1) : 0;
    public bool DecHasLine => _dLines > 0;
    double _decLo;
    /// <summary>Centre (LO) of the decimated display spectrum. Independent of the baseband carrier so the view can be
    /// retuned instantly without clearing the stored baseband; 0 = follow CarrierHz.</summary>
    public double DecCentreHz
    {
        get { lock (_cfgLock) return _decLo > 0 ? _decLo : _carrier; }
        set { lock (_cfgLock) { if (value == _decLo) return; _decLo = value; DecReset(); } }
    }
    /// <summary>Seconds between decimated spectrum lines (one hop).</summary>
    public double DecLineSeconds => (double)_dNeed * _decD / NominalRate;
    /// <summary>Seconds between full-band spectrum lines (one hop).</summary>
    public double SpectrumLineSeconds => (double)_specNeed / NominalRate;

    double _dI, _dQ; int _dN; double _d2I, _d2Q; int _d2N;
    double[] _dRe, _dIm, _dWin, _wRe, _wIm; int _dFill, _dSince, _dNeed; long _dLines; Fft _dFft;

    void DecReset()
    {
        _dI = _dQ = 0; _dN = 0; _d2I = _d2Q = 0; _d2N = 0;
        _dRe = null; _dFill = 0; _dSince = 0; _dLines = 0; _dNeed = 1;
    }

    void DecAdd(double i, double q, double fo, double carrier)
    {
        // first boxcar over D, then a second boxcar over D (cascaded): better alias rejection than one
        _dI += i; _dQ += q;
        if (++_dN < _decD) return;
        double a = _dI / _decD, b = _dQ / _decD; _dI = _dQ = 0; _dN = 0;
        _d2I += a; _d2Q += b;
        // second stage: running mean of the last two first-stage outputs (cheap extra rejection)
        double zi = 2 * (a + _prevA) / 2, zq = 2 * (b + _prevB) / 2; _prevA = a; _prevB = b;
        if (_dRe == null || _dRe.Length != _decN)
        {
            _dRe = new double[_decN]; _dIm = new double[_decN]; _wRe = new double[_decN]; _wIm = new double[_decN];
            _dWin = new double[_decN];
            for (int k = 0; k < _decN; k++) _dWin[k] = 0.5 - 0.5 * Math.Cos(2 * Math.PI * k / _decN);
            _dFft = new Fft(_decN);
            // prefill with silence: first line after one hop, not a whole FFT length (which can be minutes at high decimation)
            int h0 = Math.Min(_decN, Math.Max(1, (int)Math.Round(_decN * (1 - Math.Clamp(SpectrumOverlap, 0, 0.95)))));
            _dFill = _decN - h0; _dSince = 0; _dNeed = h0;
        }
        _dRe[_dFill] = zi; _dIm[_dFill] = zq; _dFill++; _dSince++;
        if (_dFill < _decN) return;

        for (int k = 0; k < _decN; k++) { _wRe[k] = _dRe[k] * _dWin[k]; _wIm[k] = _dIm[k] * _dWin[k]; }
        _dFft.Transform(_wRe, _wIm);
        var db = new float[_decN];
        double norm = 1.0 / ((double)_decN * _decN);
        for (int j = 0; j < _decN; j++)
        {
            int k = (j + _decN / 2) % _decN;            // fftshift: j = 0 is LO - span/2
            db[j] = (float)(10 * Math.Log10((_wRe[k] * _wRe[k] + _wIm[k] * _wIm[k]) * norm + 1e-24));
        }
        double fsd = fo / (double)_decD;
        DecimatedLine?.Invoke(db, fsd / _decN, carrier - fsd / 2);
        _dLines++;
        int hop = Math.Max(1, (int)Math.Round(_decN * (1 - Math.Clamp(SpectrumOverlap, 0, 0.95))));
        hop = Math.Max(hop, (int)Math.Ceiling(fsd / 20));          // at most 20 lines/s
        int keep = _decN - Math.Min(hop, _decN);
        Array.Copy(_dRe, _decN - keep, _dRe, 0, keep); Array.Copy(_dIm, _decN - keep, _dIm, 0, keep);
        _dFill = keep; _dSince = 0; _dNeed = Math.Min(hop, _decN);
    }
    double _prevA, _prevB, _loPh;

    // ---- PPS channel crosstalk canceller ----
    // The beacon audio on the left channel can leak into the PPS channel (soundcard crosstalk, shared ground).
    // An NLMS adaptive filter learns that leakage path from the left channel and subtracts it, whatever the
    // beacon's frequency or mode. The PPS pulse is not on the left channel, so it passes through unchanged
    // (no filter ringing). The PPS channel is delayed by CxDelay samples so the filter can model a path either
    // side of zero delay; edge positions are corrected for that delay.
    public bool PpsHighPass { get; set; } = true;          // (name kept for settings) enables the crosstalk canceller
    const int CxTaps = 32, CxDelay = 8;
    readonly double[] _cxW = new double[CxTaps];
    readonly double[] _cxL = new double[CxTaps];           // recent left samples, newest first
    readonly double[] _cxR = new double[CxDelay + 1];      // PPS-channel delay line
    int _cxRPos; double _cxPow, _cxE2 = 1e-6;

    double CancelStep(double r, double l)
    {
        // shift in the newest left sample
        _cxPow += l * l - _cxL[CxTaps - 1] * _cxL[CxTaps - 1];
        Array.Copy(_cxL, 0, _cxL, 1, CxTaps - 1); _cxL[0] = l;
        // delayed PPS sample
        _cxR[_cxRPos] = r; _cxRPos = (_cxRPos + 1) % _cxR.Length;
        double rd = _cxR[_cxRPos];                             // r delayed by CxDelay samples
        double est = 0; for (int k = 0; k < CxTaps; k++) est += _cxW[k] * _cxL[k];
        double e = rd - est;
        // Slow normalised LMS update, paused whenever the residual is far above its usual level: the PPS pulse
        // must never train the canceller (it would knock the weights every second and inject noise into the
        // next pulse). Only the steady leakage is learned.
        bool quiet = e * e < 16 * _cxE2 + 1e-14;
        _cxE2 += ((quiet ? e * e : _cxE2) - _cxE2) * 1e-3;
        if (quiet)
        {
            double mu = 0.002 / (1e-9 + Math.Max(_cxPow, 0));
            for (int k = 0; k < CxTaps; k++) _cxW[k] += mu * e * _cxL[k];
        }
        return e;
    }
    // PPS pulse-shape template for burst cross-correlation
    const int TplPre = 24, TplLen = 192, TplSearch = 48;
    double[] _tpl; int _tplCount;
    const int TplSettleEdges = 10;
    public bool UseTemplateTiming { get; set; } = true;

    /// <summary>
    /// Position (in window samples) of the pulse found by cross-correlation with the template.
    /// 'coarse' is the integer threshold-crossing index; returns 'fallback' while no template exists yet.
    /// </summary>
    double RefineWithTemplate(int coarse, double fallback)
    {
        if (!UseTemplateTiming) return fallback;
        if (!PpsInvert && PpsAutoPolarity && _learnCount < 3) return fallback;   // template only from known leading edges
        if (_tpl == null && PpsCount < TplSettleEdges) return fallback;          // let the crosstalk canceller settle first
        int s0 = coarse - TplPre;                                  // segment start for this burst
        // Correlate the SECOND DIFFERENCE of the signal: it keeps the sharp pulse edge but cuts any remaining
        // low-frequency content (e.g. ~2 kHz beacon leakage: -23 dB), which would otherwise let a whole cycle of
        // the leakage win the correlation. It is a 3-tap FIR, so it adds no ringing.
        double X(int j) => j >= 0 && j < _ppsWin.Count ? _ppsWin[j] : 0;
        double Seg(int i) { int j = s0 + i; return X(j + 1) - 2 * X(j) + X(j - 1); }
        if (_tpl == null)
        {
            _tpl = new double[TplLen];
            for (int i = 0; i < TplLen; i++) _tpl[i] = Seg(i);
            _tplCount = 1;
            return fallback;
        }
        // correlation over lags -TplSearch..+TplSearch
        double Corr(int lag) { double c = 0; for (int i = 0; i < TplLen; i++) c += _tpl[i] * Seg(i + lag); return c; }
        int bl = 0; double bc = double.NegativeInfinity;
        var cs = new double[2 * TplSearch + 1];
        for (int lag = -TplSearch; lag <= TplSearch; lag++) { double c = Corr(lag); cs[lag + TplSearch] = c; if (c > bc) { bc = c; bl = lag; } }
        double frac = 0;
        if (bl > -TplSearch && bl < TplSearch)
        {
            double c0 = cs[bl + TplSearch - 1], c1 = cs[bl + TplSearch], c2 = cs[bl + TplSearch + 1];
            double den = c0 - 2 * c1 + c2;
            if (den < 0) frac = Math.Clamp(0.5 * (c0 - c2) / den, -0.5, 0.5);
        }
        // update the template slowly with this burst, aligned to it
        // average the first 20 aligned bursts, then freeze: a template that keeps adapting drifts slowly
        // (alignment is to whole samples), which would bias the measured sample rate
        double w = _tplCount < 20 ? 1.0 / (_tplCount + 1) : 0.0;
        for (int i = 0; i < TplLen; i++) _tpl[i] += (Seg(i + bl) - _tpl[i]) * w;
        _tplCount++;
        // the template's reference point is TplPre samples after its start
        double P = s0 + bl + frac + TplPre;

        // The template decides WHICH cycle is right; the threshold crossing (interpolated, precise to a small
        // fraction of a sample) gives the fine timing. The crossing sits at a fixed offset from the template
        // position; when it agrees with that offset (within 3 samples) it is used, otherwise the threshold has
        // jumped a cycle and the template position plus the learned offset is used instead.
        double d = fallback - P;
        if (!_tdInit) { _tdAvg = d; _tdInit = true; }
        if (Math.Abs(d - _tdAvg) < 3) { _tdAvg += (d - _tdAvg) * 0.05; return fallback; }
        return P + _tdAvg;
    }

    double _tdAvg; bool _tdInit;

    // ---- centroid timing (as vlfrx-tools vttime -m centroid) ----
    /// <summary>Time each pulse by its centroid. Needs an RC-shaped pulse (smooth hump, ~2 ms, not clipped).</summary>
    public bool PpsCentroid { get; set; }
    double _coAvg; bool _coInit; int _coCount;
    double _cw1, _cw2; int _cwCount;

    /// <summary>
    /// Centroid (window index) of the pulse whose peak is at 'peak', in polarity 'sign'. The integration runs out
    /// from the peak until the pulse falls below max(peak/100, 4x the noise), similar to vttime w=auto.
    /// NaN if the pulse runs off either end of the window.
    /// </summary>
    double Centroid(int peak, int sign, int anchor)
    {
        int n = _ppsWin.Count;
        double vmax = sign * _ppsWin[peak];
        // Noise from the END of the window (the pulse has gone; the window start is already on the rising slope),
        // using sample-to-sample differences so a slow tail or AC-coupling droop does not count as noise.
        int m = Math.Min(400, n / 3);
        double ss = 0; for (int i = n - m + 1; i < n; i++) { double dd = _ppsWin[i] - _ppsWin[i - 1]; ss += dd * dd; }
        double noise = Math.Sqrt(ss / Math.Max(1, m - 1) / 2);
        // 1% of the peak: the long low tails beyond that add noise (with a long lever arm) but almost no signal
        double floor = Math.Max(vmax / 100, 4 * noise);
        int a1 = peak, a2 = peak;
        while (a1 > 0 && sign * _ppsWin[a1] > floor) a1--;
        while (a2 < n - 1 && sign * _ppsWin[a2] > floor) a2++;
        if (a1 <= 0 || a2 >= n - 1) return double.NaN;
        // Learn the integration limits over the first pulses, then hold them fixed, anchored to the rising-edge
        // crossing (stable to a fraction of a sample) rather than the peak sample (which wanders on a flat-topped
        // hump): either way of moving the limits with noise would jitter the centroid.
        if (_cwCount < 10) { _cw1 += (anchor - a1); _cw2 += (a2 - anchor); _cwCount++; }
        else
        {
            a1 = anchor - (int)Math.Round(_cw1 / _cwCount); a2 = anchor + (int)Math.Round(_cw2 / _cwCount);
            if (a1 <= 0 || a2 >= n - 1) return double.NaN;
        }
        double sum = 0, mom = 0;
        for (int i = a1; i <= a2; i++) { double v = sign * _ppsWin[i]; sum += v; mom += v * i; }
        return sum > 0 ? mom / sum : double.NaN;
    }
    void ResetTemplate() { _tpl = null; _tplCount = 0; _tdInit = false; _coInit = false; _coCount = 0; _cw1 = _cw2 = 0; _cwCount = 0; }

    void FinishWindow(double nowSw, long blockEnd)
    {
        // largest excursion allowed by the polarity mode
        int best = -1; double bestVal = 0;
        for (int i = 0; i < _ppsWin.Count; i++)
        {
            double s = _ppsWin[i];
            // once the leading-edge polarity is learned, only that sign can be chosen: with a short pulse the
            // opposite-sign trailing spike lands inside the same 30 ms window and can be as big as the leading one
            double m = PpsInvert ? -s : (PpsAutoPolarity && _learnCount >= 3) ? _learnSign * s : PpsAutoPolarity ? Math.Abs(s) : s;
            if (m > bestVal) { bestVal = m; best = i; }
        }
        _winEnd = -1;
        if (best < 0) return;
        int sign = _ppsWin[best] < 0 ? -1 : 1;
        // Time the pulse at the FIRST crossing of 40% of the peak (in the chosen polarity) in the window.
        // Some PPS spikes have two lobes a fraction of a millisecond apart whose heights swap from second
        // to second; timing from the tallest lobe then jumps between them (seen: +/-21 samples). The first
        // crossing is the pulse's leading edge whichever lobe is taller.
        double half = 0.4 * sign * _ppsWin[best];
        int kk = 0;
        while (kk < best && sign * _ppsWin[kk] < half) kk++;
        double e;
        if (kk > 0)
        {
            double y0 = sign * _ppsWin[kk - 1], y1 = sign * _ppsWin[kk];
            e = _winStart + kk - 1 + (half - y0) / (y1 - y0);
        }
        else e = _winStart + best;

        // Refine with the whole pulse shape. A PPS edge that arrives as a ringing burst has no single
        // well-defined crossing: any threshold can pick a different cycle each second. Cross-correlating the
        // burst against a template (the first burst, then a slow running average of aligned bursts) uses every
        // cycle, so the position is consistent to a small fraction of a sample.
        int coarse = Math.Clamp((int)Math.Round(e - _winStart), 0, _ppsWin.Count - 1);
        if (PpsCentroid)
        {
            // vlfrx-tools style: centre of mass of an RC-shaped pulse (every sample contributes; sub-sample
            // precision; no thresholds, so no cycle ambiguity). Referred back to the leading edge by a learned
            // constant offset so the absolute timing stays the same as edge mode.
            double c = Centroid(best, sign, coarse);
            if (!double.IsNaN(c))
            {
                double off = c - (e - _winStart);
                if (!_coInit || (_coCount < 20 && Math.Abs(off - _coAvg) > 50)) { _coAvg = off; _coInit = true; _coCount = 1; }
                else if (_coCount < 20) { _coCount++; _coAvg += (off - _coAvg) / _coCount; }   // then frozen
                e = _winStart + c - _coAvg;
            }
        }
        else e = _winStart + RefineWithTemplate(coarse, e - _winStart);

        _lastSpikeIdx = (long)e;   // quiet period counts from the main spike
        // learn the leading-edge polarity; once 3 agree, only that polarity can trigger
        if (sign == _learnSign) { if (_learnCount < 100) _learnCount++; }
        else if (_learnCount < 3) { _learnSign = sign; _learnCount = 1; ResetTemplate(); }
        else if (--_learnCount < 3) { _learnSign = sign; _learnCount = 1; ResetTemplate(); }
        double amp = Math.Abs(_ppsWin[best]);
        _ampEma = _ampEma <= 0 ? amp : _ampEma + (amp - _ampEma) * 0.2;
        _lastAcceptIdx = (long)e;
        PpsNegative = sign < 0;
        double eSw = nowSw - (blockEnd - e) / _rateEst;
        if (_trigPending.Count < 4) _trigPending.Enqueue(e + _scopeDelay);   // scope trigger, in ring (stream) sample coordinates
        OnEdge(e, eSw);
    }

    /// <summary>No GPS: skip PPS detection and time the audio from the PC clock, assuming the nominal sample rate.
    /// Synthetic one-second edges are placed where the PC clock crosses each UTC second, then stepped by exactly
    /// NominalRate samples; they are re-phased if the soundcard drifts more than 20 ms from the PC clock.</summary>
    public bool NoPps { get; set; }
    double _synthNext = double.NaN;

    // ---------- pre-timestamped input (vlfrx-tools stream) ----------
    /// <summary>Input already carries UTC timestamps (vlfrx-tools TCP stream): no PPS detection; one-second edges are
    /// placed where the stream's own timestamps cross each UTC second.</summary>
    public bool StreamTimed { get; set; }
    long? _forceLabel;
    float[] _zeros = Array.Empty<float>();
    double _stT0 = double.NaN, _stRate;

    /// <summary>Feed a block whose first sample is at UTC <paramref name="t0"/> and whose true rate is <paramref name="rate"/>.
    /// <paramref name="brk"/> = data was lost before this block.</summary>
    public void FeedTimed(float[] samples, int n, double t0, double rate, bool brk)
    {
        if (brk && !double.IsNaN(_stT0))
        {
            Log?.Invoke("Stream break: resynchronising");
            FlushRun(); _lastEdge = null; _lastLabel = null; _segments.Clear(); CloseFiles(); ResetEdgeHistory();
        }
        if (_zeros.Length < n) _zeros = new float[n];
        _stT0 = t0; _stRate = rate;
        Feed(samples, _zeros, n, Clock());
    }

    void StreamEdges(long blockStart, int n, double nowSw)
    {
        if (double.IsNaN(_stT0)) return;
        for (long s = (long)Math.Ceiling(_stT0 - 1e-9); ; s++)
        {
            double off = (s - _stT0) * _stRate;   // samples from block start
            if (off >= n) break;
            if (off < 0) continue;
            double e = blockStart + off;
            _forceLabel = s;
            try { OnEdge(e, nowSw - (blockStart + n - e) / _stRate); }
            finally { _forceLabel = null; }
        }
    }

    void SyntheticEdges(long blockEnd, double nowSw)
    {
        double rate = NominalRate;
        double pcEnd = (DateTime.UtcNow - DateTime.UnixEpoch).TotalSeconds - (Clock() - nowSw);   // PC UTC at blockEnd
        if (double.IsNaN(_synthNext))
        {
            double s0 = Math.Floor(pcEnd) + 1;
            _synthNext = blockEnd + (s0 - pcEnd) * rate;
            Log?.Invoke("No PPS: timing from the PC clock at the nominal sample rate");
        }
        while (_synthNext <= blockEnd)
        {
            double pcAt = pcEnd - (blockEnd - _synthNext) / rate;   // PC time of this edge
            double err = pcAt - Math.Round(pcAt);
            if (Math.Abs(err) > 0.020)
            {
                Log?.Invoke($"No PPS: soundcard drifted {err * 1000:+0;-0} ms from the PC clock, re-phasing");
                _synthNext = double.NaN;
                FlushRun(); _lastEdge = null; _lastLabel = null; _segments.Clear(); CloseFiles(); ResetEdgeHistory();
                return;
            }
            OnEdge(_synthNext, nowSw - (blockEnd - _synthNext) / rate);
            _synthNext += rate;
        }
    }

    void OnEdge(double e, double eSw)
    {
        PpsCount++;
        long? cand = Candidate(eSw);

        if (!_lastEdge.HasValue)
        {
            _lastEdge = e; _lastLabel = cand; _mismatch = 0;
            StartRun(e, cand);
            return;
        }
        double gap = e - _lastEdge.Value;
        int nsec = (int)Math.Round(gap / _rateEst);
        if (nsec < 1) return;   // glitch
        bool fitted = _fitRate > 0 && _edgeHist.Count >= 10;
        double dev = gap - nsec * (fitted ? _fitRate : _rateEst);
        bool glitch = nsec > 3 || Math.Abs(dev) > (fitted ? GlitchSamples : 0.002 * _rateEst);
        if (glitch && _lastLabel.HasValue && _run.Count > 3 && ++_badEdges < 3)
        {
            Log?.Invoke($"PPS edge ignored ({dev:+0.0;-0.0} samples off expected)");
            return;
        }
        if (nsec > 3 || Math.Abs(gap - nsec * _rateEst) > 0.002 * _rateEst)
        {
            _badEdges = 0;
            Log?.Invoke($"PPS interval rejected ({gap:F1} samples), resync");
            FlushRun();
            _lastEdge = e; _lastLabel = cand; _segments.Clear(); CloseFiles();
            StartRun(e, cand);
            ResetEdgeHistory();
            return;
        }
        _badEdges = 0;
        double rate = gap / nsec;
        _dbgPpm.Add((gap - nsec * NominalRate) / (nsec * NominalRate) * 1e6);
        if (_dbgPpm.Count >= 10 && DebugPps && !NoPps && !StreamTimed)
        {
            Log?.Invoke($"PPS dbg: per-second ppm [{string.Join(" ", _dbgPpm.Select(p => p.ToString("+0;-0")))}] " +
                        $"spike {(PpsNegative ? "-" : "+")}{_peak:0.0000} fit {MeasuredRate:0.0000} Hz jitter {EdgeJitterUs:0.0} us label-PC {LabelMinusPc * 1000:+0.0;-0.0} ms edge@{e:0.0}");
            _dbgPpm.Clear();
        }
        AddEdgeHistory(e, nsec);
        _rateEst = Math.Abs(_rateEst - NominalRate) > 0.01 * NominalRate || PpsCount < 3 ? rate : _rateEst + (rate - _rateEst) * 0.1;

        long? label = _lastLabel.HasValue ? _lastLabel + nsec : cand;
        if (cand.HasValue && label.HasValue && cand != label)
        {
            if (++_mismatch >= 3)
            {
                Log?.Invoke($"UTC label corrected by {cand - label} s");
                label = cand; _mismatch = 0;
                _segments.Clear(); CloseFiles();
                _lastEdge = e; _lastLabel = label;
                StartRun(e, label);
                return;
            }
        }
        else _mismatch = 0;

        if (label.HasValue)
        {
            if (_run.Count == 0 || !_lastLabel.HasValue) StartRun(e, label);
            else { _run.Add((e, label.Value)); ProcessRun(false); }
        }
        _lastEdge = e; _lastLabel = label;

        if (label.HasValue)
        {
            double pcUtc = (DateTime.UtcNow - DateTime.UnixEpoch).TotalSeconds - (Clock() - eSw);
            LabelMinusPc = label.Value - pcUtc;
        }
    }

    long? Candidate(double eSw)
    {
        if (_forceLabel.HasValue) { TimeSource = "vlfrx stream"; return _forceLabel; }
        if (_nmea != null && _nmea.TryGetLatest(out double utc, out double arr) && Clock() - arr < 5)
        {
            double x = eSw - arr;                        // edge relative to NMEA arrival
            NmeaPhase = ((arr - eSw) % 1 + 1) % 1;
            TimeSource = "NMEA";
            // the sentence labels the PPS edge that preceded its arrival
            return (long)Math.Round(utc) + (long)Math.Ceiling(x - 1e-9) + LabelOffset;
        }
        if (AllowPcClockFallback)
        {
            TimeSource = "PC clock";
            double pcUtc = (DateTime.UtcNow - DateTime.UnixEpoch).TotalSeconds - (Clock() - eSw);
            return (long)Math.Round(pcUtc) + LabelOffset;
        }
        TimeSource = "none";
        return null;
    }

    float Interp(double pos)
    {
        double rel = pos - _bufBase;
        int i = (int)Math.Floor(rel);
        double f = rel - i;
        if (i < 1 || i + 2 >= _buf.Count) return i >= 0 && i < _buf.Count ? _buf[i] : 0f;
        double y0 = _buf[i - 1], y1 = _buf[i], y2 = _buf[i + 1], y3 = _buf[i + 2];
        // Catmull-Rom cubic
        double a = -0.5 * y0 + 1.5 * y1 - 1.5 * y2 + 0.5 * y3;
        double b = y0 - 2.5 * y1 + 2 * y2 - 0.5 * y3;
        double c = -0.5 * y0 + 0.5 * y2;
        return (float)(((a * f + b) * f + c) * f + y1);
    }

    readonly float[] _outSec = new float[400000];

    void ProcessSegment(double e0, double e1, int nsec, long utc0)
    {
        double carrier;
        lock (_cfgLock) carrier = _carrier;
        int fo = OutRate;
        int bins = BasebandStore.BinsPerSec;
        int perBin = fo / bins;
        double scale = (e1 - e0) / nsec;

        for (int s = 0; s < nsec; s++)
        {
            long utc = utc0 + s;
            var iq = new float[2 * bins];
            double cyc0 = (double)(((decimal)carrier * utc) % 1m);
            double iAcc = 0, qAcc = 0;
            for (int k = 0; k < fo; k++)
            {
                double pos = e0 + (s + k / (double)fo) * scale;
                float y = Interp(pos);
                _outSec[k] = y;
                double ph = 2 * Math.PI * (cyc0 + carrier * k / fo);
                double cph = Math.Cos(ph), sph = Math.Sin(ph);
                iAcc += y * cph;
                qAcc -= y * sph;
                if ((k + 1) % perBin == 0)
                {
                    int b = k / perBin;
                    if (b < bins) { iq[2 * b] = (float)(2 * iAcc / perBin); iq[2 * b + 1] = (float)(2 * qAcc / perBin); }
                    iAcc = qAcc = 0;
                }
            }
            Store.Put(utc, iq);
            WriteRecordings(utc, iq, fo, carrier);
            try { Q65?.AddSecond(utc, _outSec, fo); } catch (Exception ex) { Log?.Invoke("Q65 audio error: " + ex.Message); }
        }
        Store.Prune(utc0 - (long)(RetainHours * 3600));
    }

    void WriteRecordings(long utc, float[] iq, int fo, double carrier)
    {
        bool contiguous = utc == _lastWritten + 1;
        bool hour = utc % 3600 == 0;
        try
        {
            if (!RecordWav && _wav != null) { _wav.Dispose(); _wav = null; }
            if (!RecordBaseband && _bb != null) { _bb.Dispose(); _bb = null; }

            string stamp = DateTime.UnixEpoch.AddSeconds(utc).ToString("yyyyMMdd_HHmmss");
            if (RecordWav)
            {
                if (_wav == null || !contiguous || hour)
                {
                    _wav?.Dispose();
                    Directory.CreateDirectory(RecordDir);
                    _wav = new WavFloatWriter(Path.Combine(RecordDir, $"{stamp}Z_{fo}.wav"), fo);
                    Log?.Invoke($"Recording {_wav.Path}");
                }
                _wav.Write(_outSec, fo);
            }
            if (RecordBaseband)
            {
                int slot = Math.Max(60, BasebandSlotSec);
                if (_bb == null || !contiguous || utc % slot == 0 || _reopenBaseband)
                {
                    _bb?.Dispose();
                    Directory.CreateDirectory(RecordDir);
                    long slotStart = utc - ((utc % slot) + slot) % slot;
                    BasebandSlotStart = slotStart;
                    string slotStamp = DateTime.UnixEpoch.AddSeconds(slotStart).ToString("yyyyMMdd_HHmmss");
                    string p = Path.Combine(RecordDir, $"{slotStamp}Z_{carrier:0.###}Hz.ebb");
                    if (File.Exists(p)) p = Path.Combine(RecordDir, $"{slotStamp}Z_{carrier:0.###}Hz_from{stamp[9..]}.ebb");
                    BasebandFile = p;
                    _bb = new BinaryWriter(File.Create(p));
                    BasebandStore.WriteHeader(_bb, carrier);
                    _reopenBaseband = false;
                    Log?.Invoke($"Recording baseband {p}");
                }
                BasebandStore.WriteRecord(_bb, utc, iq);
                BasebandLastUtc = utc;
                if (utc % 10 == 0) _bb.Flush();
            }
        }
        catch (Exception ex)
        {
            Log?.Invoke("Record error: " + ex.Message);
            RecordWav = RecordBaseband = false;
            CloseFiles();
        }
        _lastWritten = utc;
    }

    public void CloseFiles()
    {
        try { _wav?.Dispose(); } catch { }
        try { _bb?.Dispose(); } catch { }
        _wav = null; _bb = null;
        _lastWritten = long.MinValue;
    }

    /// <summary>
    /// One spectrum line per FFT: Hann-windowed N-point FFT, advancing by N*(1-overlap) samples.
    /// </summary>
    void Spectrum(float[] left, int n)
    {
        int N = FftSize;
        int hop = Math.Max(1, (int)Math.Round(N * (1 - Math.Clamp(SpectrumOverlap, 0, 0.95))));
        hop = Math.Max(hop, (int)(NominalRate / 5));    // at most 5 lines/s so small FFTs cannot flood the display
        if (_fft == null || _fft.Size != N)
        {
            _fft = new Fft(N);
            _specBuf = new double[N]; _specRe = new double[N]; _specIm = new double[N]; _win = new double[N];
            for (int i = 0; i < N; i++) _win[i] = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / N);
            // prefill with silence so the first line comes after one hop instead of a whole FFT length;
            // early lines are built partly from zeros and fill in as real audio replaces them
            _specFill = N - Math.Min(hop, N); _specLines = 0; _specSinceLine = 0;
        }
        _specNeed = hop;
        for (int i = 0; i < n; i++)
        {
            _specBuf[_specFill++] = left[i];
            _specSinceLine++;
            if (_specFill == N)
            {
                _specLines++; _specSinceLine = 0; _specNeed = hop;
                for (int k = 0; k < N; k++) { _specRe[k] = _specBuf[k] * _win[k]; _specIm[k] = 0; }
                _fft.Transform(_specRe, _specIm);
                var db = new float[N / 2];
                double norm = 1.0 / ((double)N * N);
                for (int k = 0; k < N / 2; k++)
                    db[k] = (float)(10 * Math.Log10((_specRe[k] * _specRe[k] + _specIm[k] * _specIm[k]) * norm + 1e-20));
                SpectrumLine?.Invoke(db, MeasuredRate / N);
                int keep = N - Math.Min(hop, N);
                Array.Copy(_specBuf, N - keep, _specBuf, 0, keep);
                _specFill = keep;
            }
        }
    }
}
