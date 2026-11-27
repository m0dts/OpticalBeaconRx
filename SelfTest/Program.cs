using System.Numerics;
using OpticalBeaconRx.Core;

// 1) Codec: encode, add noise at given Eb/N0, decode.
var rnd = new Random(1);
double Gauss() { double u1 = 1 - rnd.NextDouble(), u2 = rnd.NextDouble(); return Math.Sqrt(-2 * Math.Log(u1)) * Math.Cos(2 * Math.PI * u2); }

foreach (var (code, msg, ebn0) in new[] { ("8K19A", "G3XYZ 73", 3.0), ("4K13A", "TEST", 4.0), ("16K21A", "HELLO", 2.0) })
{
    var c = new EbNautCodec(code, EbNautCodec.CountChars(msg));
    var tx = c.EncodeSymbols(msg);
    double info = (c.LB - c.CrcLen) * 5.7 / 6;
    double esn0 = Math.Pow(10, ebn0 / 10) * info / c.Nsymbols;
    double sigma = Math.Sqrt(1 / (2 * esn0));   // per I/Q component, unit amplitude
    double ph = 1.234;
    var amps = new Complex[c.Nsymbols];
    for (int i = 0; i < c.Nsymbols; i++)
        amps[i] = tx[i] * new Complex(Math.Cos(ph), Math.Sin(ph)) + new Complex(sigma * Gauss(), sigma * Gauss());
    var sw = System.Diagnostics.Stopwatch.StartNew();
    var r = c.Decode(amps);
    Console.WriteLine($"Codec {code} '{msg}' Eb/N0 {ebn0} dB -> '{r.Text}' crc={r.CrcOk} ok={r.Success} est {r.EbN0dB:0.0} dB ({sw.ElapsedMilliseconds} ms)");
}

// 2) Full chain: free-running soundcard (+37 ppm), PPS on right, NMEA labels, BPSK carrier on left.
{
    string msg = "M0DTS";
    var c = new EbNautCodec("8K19A", EbNautCodec.CountChars(msg));
    var tx = c.EncodeSymbols(msg);
    double S = 0.5, fc = 8270.25, trueRate = 48000 * (1 + 37e-6);
    long utcStart = (long)(new DateTime(2026, 11, 14, 12, 0, 0, DateTimeKind.Utc) - DateTime.UnixEpoch).TotalSeconds;
    long msgStart = utcStart + 5;
    double totalSec = 5 + c.Nsymbols * S + 4 + 20;   // +20 s for the PPS smoothing delay
    double simClock = 1000;          // fake stopwatch seconds at utcStart
    var nmea = new NmeaReader();
    var rx = new Receiver(48000, nmea) { AllowPcClockFallback = false, DebugPps = false };
    double now = simClock;
    rx.Clock = () => now;
    rx.CarrierHz = fc - 0.25;        // LO slightly off; decoder should apply offset
    rx.Log += m => Console.WriteLine("  rx: " + m);
    rx.RecordDir = @"C:\Users\rob\AppData\Local\Temp\claude\c0d006f6fda934cc\b9f561e8-5414-4c0f-9fa6-3d9d410f5474\scratchpad\slots"; rx.RecordBaseband = true; rx.BasebandSlotSec = 60;

    int block = 2400;
    var L = new float[block]; var R = new float[block];
    long nTotal = (long)(totalSec * trueRate);
    double amp = 0.02, noise = 0.2;   // carrier well below wideband noise
    long nextNmeaSec = utcStart;
    for (long n0 = 0; n0 < nTotal; n0 += block)
    {
        for (int i = 0; i < block; i++)
        {
            double t = (n0 + i) / trueRate;              // true seconds since utcStart
            double tu = utcStart + t;
            double sig = 0;
            double rel = tu - msgStart;
            if (rel >= 0 && rel < c.Nsymbols * S) sig = tx[(int)(rel / S)] * amp * Math.Cos(2 * Math.PI * ((fc * (tu - utcStart)) % 1.0) + 0.7);
            L[i] = (float)(sig + noise * Gauss());
            double fracSec = t - Math.Floor(t);
            R[i] = fracSec < 0.01 ? 0.8f : 0f;           // 10 ms PPS pulse
        }
        double tEnd = (n0 + block) / trueRate;
        now = simClock + tEnd + 0.03;                      // 30 ms audio latency
        // NMEA arrives 250 ms after each PPS
        while (nextNmeaSec - utcStart + 0.25 <= tEnd)
        {
            var dt = DateTime.UnixEpoch.AddSeconds(nextNmeaSec);
            string body = $"GPRMC,{dt:HHmmss}.00,A,5130.0000,N,00010.0000,W,0.0,0.0,{dt:ddMMyy},,,A";
            int cs = 0; foreach (char ch in body) cs ^= ch;
            nmea.Parse($"${body}*{cs:X2}", simClock + (nextNmeaSec - utcStart) + 0.25);
            nextNmeaSec++;
        }
        rx.Feed(L, R, block, now);
    }
    Console.WriteLine($"Chain: measured rate {rx.MeasuredRate:0.000} (true {trueRate:0.000}), buffered {rx.Store.Count} s, locked {rx.PpsLocked}");
    var syms = rx.Store.Symbols(msgStart, S, c.Nsymbols, 0.25, out int missing);
    var r = c.Decode(syms);
    Console.WriteLine($"Chain decode: '{r.Text}' ok={r.Success} Eb/N0 est {r.EbN0dB:0.0} dB missing={missing} phase {r.RefPhaseDeg:0}");
    var wrongStart = rx.Store.Symbols(msgStart + 1, S, c.Nsymbols, 0.25, out _);
    Console.WriteLine($"Chain decode with 1 s timing error: ok={c.Decode(wrongStart).Success}");
}

// 3) GPS status parsing
{
    var g = new NmeaReader();
    string[] lines = { "GPGGA,120000.00,5130.1234,N,00010.5000,W,1,09,0.9,45.0,M,47.0,M,,", "GPGSA,A,3,01,02,03,,,,,,,,,,1.5,0.9,1.2", "GPGSV,3,1,12,01,40,083,46", "GLGSV,2,1,06,65,40,083,46" };
    foreach (var b in lines) { int cs = 0; foreach (char ch in b) cs ^= ch; g.Parse($"${b}*{cs:X2}", 10); }
    Console.WriteLine(g.StatusText(10.5));
}

// 4) UBX timepulse frames
{
    var cfg = Ubx.TimepulseConfig.OnePps(100, false, true, 50);
    var frame = Ubx.Frame(0x06, 0x31, Ubx.BuildTp5(cfg));
    Console.WriteLine("CFG-TP5 1PPS frame: " + BitConverter.ToString(frame));
    var g = new NmeaReader();
    g.UbxMessage += m => Console.WriteLine("  " + m);
    string body = "GPGGA,120000.00,5130.1234,N,00010.5000,W,1,09,0.9,45.0,M,47.0,M,,"; int cs = 0; foreach (char ch in body) cs ^= ch;
    var stream = new List<byte>();
    stream.AddRange(System.Text.Encoding.ASCII.GetBytes($"${body}*{cs:X2}\r\n"));
    stream.AddRange(frame);                                   // device echoing config as poll response
    stream.AddRange(Ubx.Frame(0x05, 0x01, new byte[] { 0x06, 0x31 }));
    stream.AddRange(System.Text.Encoding.ASCII.GetBytes($"${body}*{cs:X2}\r\n"));
    // feed in awkward chunks
    var arr = stream.ToArray();
    for (int i = 0; i < arr.Length; i += 7) g.FeedBytes(arr.Skip(i).Take(7).ToArray(), 1);
    Console.WriteLine("  " + g.StatusText(1.1) + $"  (NMEA msgs {g.SentenceCount})");
}

// 5) Weak, negative, AC-coupled PPS (differentiated edges) is detected with auto polarity
{
    var rx = new Receiver(48000, null) { AllowPcClockFallback = true };
    var L = new float[4800]; var R = new float[4800];
    double hp = 0, prevIn = 0;                         // 1st-order high-pass, ~5 Hz corner
    double a = 1 / (1 + 2 * Math.PI * 5 / 48000);
    for (long n0 = 0; n0 < 48000 * 8; n0 += 4800)
    {
        for (int i = 0; i < 4800; i++)
        {
            double t = (n0 + i) / 48000.0;
            double inp = (t % 1.0) < 0.1 ? -0.01 : 0;  // 100 ms negative pulse, 1% FS
            hp = a * (hp + inp - prevIn); prevIn = inp;
            R[i] = (float)(hp + 0.0005 * Gauss()); L[i] = (float)(0.01 * Gauss());
        }
        rx.Feed(L, R, 4800, n0 / 48000.0);
    }
    var hist = (System.Collections.IList)typeof(Receiver).GetField("_edgeHist", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).GetValue(rx);
    Console.WriteLine($"Weak negative AC-coupled PPS: edges {rx.PpsCount} (expect 7-8), negative={rx.PpsNegative}, rate {rx.MeasuredRate:0.0}, L {rx.LevelL:0.000} R {rx.LevelR:0.000} mono={rx.ChannelsIdentical}");
}

// 6) MTK detection and PMTK replies
{
    var g = new NmeaReader();
    g.UbxMessage += m => Console.WriteLine("  " + m);
    foreach (var l in new[] { "$GPGGA,173919.000,5429.7065,N,00117.0146,W,1,05,2.5,66.2,M,47.5,M,,0000*76", "$GPRMC,173919.000,A,5429.7065,N,00117.0146,W,0.12,272.49,191126,,,A*77", Mtk.WithChecksum("PMTK001,285,3") })
        g.FeedBytes(System.Text.Encoding.ASCII.GetBytes(l + "\r\n"), 5);
    Console.WriteLine("  " + g.StatusText(5.2) + "  utc=" + DateTime.UnixEpoch.AddSeconds(g.LastUtc).ToString("u"));
    Console.WriteLine("  cmd: " + Mtk.WithChecksum(Mtk.PpsCommand(4, 100)));
}

// 7) 200 ms AC-coupled inverted pulse, capture starting mid-pulse: must lock to the LEADING edge
foreach (double startPhase in new[] { 0.0, 0.05, 0.15, 0.5, 0.9 })
{
    var rx = new Receiver(48000, null) { AllowPcClockFallback = true };
    var L = new float[4800]; var R = new float[4800];
    double hp = 0, prevIn = 0, a = 1 / (1 + 2 * Math.PI * 20 / 48000);
    var edges = new List<double>();
    rx.Log += _ => { };
    double lastCount = 0;
    for (long n0 = 0; n0 < 48000 * 10; n0 += 4800)
    {
        for (int i = 0; i < 4800; i++)
        {
            double t = (n0 + i) / 48000.0 + startPhase;
            double inp = (t % 1.0) < 0.2 ? -0.05 : 0;
            hp = a * (hp + inp - prevIn); prevIn = inp;
            R[i] = (float)(hp * 1.1 * ((t % 1.0) > 0.1 ? 1.1 : 1.0) + 0.0005 * Gauss());
        }
        rx.Feed(L, R, 4800, n0 / 48000.0);
    }
    // the receiver's last edge position modulo 1 s tells which edge it locked to
    var fld = typeof(Receiver).GetField("_lastEdge", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
    double e = ((double?)fld.GetValue(rx)).Value / 48000.0 + startPhase;
    Console.WriteLine($"  rate {rx.MeasuredRate:0.0000} jitter {rx.EdgeJitterUs:0.0} us fit {rx.RateFitSeconds}s");
    Console.WriteLine($"start {startPhase:0.00}: locked={rx.PpsLocked} edge phase {(e % 1.0):0.000} s (0.000 = leading)");
}


// 8) Pre-blip like the user's scope: +blip 1 ms before the negative leading spike, amplitude varying
//    around the threshold, larger positive trailing spike 200 ms later. Fs true = 48000*(1+37ppm).
{
    double trueRate = 48000 * (1 + 37e-6);
    var rx = new Receiver(48000, null) { AllowPcClockFallback = true };
    var L = new float[2400]; var R = new float[2400];
    var r2 = new Random(5);
    double blipAmp = 0.025;
    for (long n0 = 0; n0 < (long)(trueRate * 90); n0 += 2400)
    {
        for (int i = 0; i < 2400; i++)
        {
            double t = (n0 + i) / trueRate;
            double ph = t % 1.0;
            if (ph < 1.0 / trueRate) blipAmp = 0.018 + 0.016 * r2.NextDouble();   // new blip size each second
            double y = 0;
            y += blipAmp * Math.Exp(-Math.Pow((ph - 0.099) / 0.0003, 2));                    // pre-blip
            y += -0.045 * Math.Exp(-(ph - 0.100) / 0.002) * (ph >= 0.100 ? 1 : 0);           // leading (negative)
            y += 0.05 * Math.Exp(-(ph - 0.300) / 0.002) * (ph >= 0.300 ? 1 : 0);             // trailing (positive)
            R[i] = (float)(y + 0.0005 * Gauss());
        }
        rx.Feed(L, R, 2400, n0 / trueRate);
    }
    Console.WriteLine($"Pre-blip PPS: rate {rx.MeasuredRate:0.0000} (true {trueRate:0.0000}, err {(rx.MeasuredRate / trueRate - 1) * 1e6:+0.00;-0.00} ppm) jitter {rx.EdgeJitterUs:0.0} us, negative={rx.PpsNegative}, locked={rx.PpsLocked}");
}



// 9) 33 us RMS PPS jitter, 8 kHz carrier: raw edges vs 15 s smoothing (coherent amplitude of a pure carrier)
foreach (int W in new[] { 0, 15 })
{
    double fc = 8270, trueRate = 48000 * (1 + 0.9e-6);
    long utc0 = 1_700_000_000;
    var rx = new Receiver(48000, null) { AllowPcClockFallback = false, SmoothSeconds = W };
    var nm = new NmeaReader(); var rxn = new Receiver(48000, nm) { AllowPcClockFallback = false, SmoothSeconds = W };
    double now = 0; rxn.Clock = () => now; rxn.CarrierHz = fc;
    var jr = new Random(9);
    double jitterSec = 0; long nextSec = 0;
    var L = new float[2400]; var R = new float[2400];
    long next = utc0;
    for (long n0 = 0; n0 < (long)(trueRate * 120); n0 += 2400)
    {
        for (int i = 0; i < 2400; i++)
        {
            double t = (n0 + i) / trueRate;
            long sec = (long)Math.Floor(t);
            if (sec != nextSec) { nextSec = sec; jitterSec = 33e-6 * Gauss(); }
            double ph = t - sec - jitterSec;                 // PPS edge seen jittered by the soundcard
            R[i] = (ph >= 0 && ph < 0.01) ? 0.5f : 0f;
            L[i] = (float)(0.1 * Math.Cos(2 * Math.PI * ((fc * t) % 1.0)));
        }
        double tEnd = (n0 + 2400) / trueRate;
        now = tEnd + 0.03;
        while (next - utc0 + 0.25 <= tEnd)
        {
            var dt = DateTime.UnixEpoch.AddSeconds(next);
            string body = $"GPRMC,{dt:HHmmss}.00,A,5130.0000,N,00010.0000,W,0.0,0.0,{dt:ddMMyy},,,A";
            int cs = 0; foreach (char ch in body) cs ^= ch;
            nm.Parse($"${body}*{cs:X2}", next - utc0 + 0.25);
            next++;
        }
        rxn.Feed(L, R, 2400, now);
    }
    // coherence: sum 60 one-second phasors; |mean| / mean|.| = 1 for perfect phase stability
    var span = rxn.Store.Span();
    var a = rxn.Store.Symbols(span.first + 20, 1.0, 60, 0, out int miss);
    double coh = a.Aggregate(Complex.Zero, (x, y) => x + y).Magnitude / a.Sum(z => z.Magnitude);
    double phRms = Math.Sqrt(a.Select(z => { double d = (z / a.Aggregate(Complex.Zero, (x, y) => x + y)).Phase; return d * d; }).Average()) * 180 / Math.PI;
    Console.WriteLine($"Jitter 33us, fc {fc} Hz, smoothing {W,2} s: coherence {coh:0.000}, phase RMS {phRms:0.0} deg, buffered {rxn.Store.Count} s, missing {miss}");
}


// 10) Exact 2010.00000 Hz tone (also BPSK version), card +0.9 ppm, 33 us PPS jitter: measured offset
foreach (bool bpsk in new[] { false, true })
{
    double fc = 2010.0, trueRate = 48000 * (1 + 0.9e-6);
    long utc0 = 1_700_000_000;
    var nm = new NmeaReader(); var rxn = new Receiver(48000, nm) { AllowPcClockFallback = false, DebugPps = false };
    double now = 0; rxn.Clock = () => now; rxn.CarrierHz = fc;
    float[] lastDb = null; double lastHz = 0;
    rxn.FftSize = 65536; rxn.SpectrumOverlap = 0.5;
    rxn.SpectrumLine += (db, hz) => { lastDb = db; lastHz = hz; };
    double jitterSec = 0; long cur = -1;
    var L = new float[2400]; var R = new float[2400]; long next = utc0; var br = new Random(3);
    int bit = 1; long bitSec = -1;
    for (long n0 = 0; n0 < (long)(trueRate * 150); n0 += 2400)
    {
        for (int i = 0; i < 2400; i++)
        {
            double t = (n0 + i) / trueRate;
            long sec = (long)Math.Floor(t);
            if (sec != cur) { cur = sec; jitterSec = double.Parse(Environment.GetEnvironmentVariable("JIT_US") ?? "33") * 1e-6 * Gauss(); }
            if (bpsk && sec / 2 != bitSec) { bitSec = sec / 2; bit = br.Next(2) == 0 ? 1 : -1; }   // 2 s symbols
            double ph = t - sec - jitterSec;
            R[i] = (ph >= 0 && ph < 0.01) ? -0.5f : 0f;
            L[i] = (float)(0.05 * (bpsk ? bit : 1) * Math.Cos(2 * Math.PI * ((fc * t) % 1.0)) + 0.05 * Gauss());
        }
        double tEnd = (n0 + 2400) / trueRate; now = tEnd + 0.03;
        while (next - utc0 + 0.25 <= tEnd)
        {
            var dt = DateTime.UnixEpoch.AddSeconds(next);
            string body = $"GPRMC,{dt:HHmmss}.00,A,5130.0000,N,00010.0000,W,0.0,0.0,{dt:ddMMyy},,,A";
            int cs = 0; foreach (char ch in body) cs ^= ch;
            nm.Parse($"${body}*{cs:X2}", next - utc0 + 0.25); next++;
        }
        rxn.Feed(L, R, 2400, now);
    }
    var sp = rxn.Store.Span();
    rxn.Store.MeasureOffset(sp.last - 59, sp.last + 1, out double off, out double snr, out int used);
    // spectrum peak, old vs new pixel mapping (1 pixel = 0.01 Hz around 2010)
    int kPk = 0; for (int k = 1; k < lastDb.Length; k++) if (lastDb[k] > lastDb[kPk]) kPk = k;
    double oldMap = Math.Floor(2010.0 / lastHz) * lastHz, centre = kPk * lastHz;
    Console.WriteLine($"{(bpsk ? "BPSK " : "Plain")} 2010 Hz: offset {off * 1000:+0.000;-0.000} mHz (S/N {snr:0} dB, {used} s); FFT peak bin centre {centre:0.0000} Hz, bin width {lastHz:0.0000} Hz");
}

// 11) Every 7th leading spike too small to detect; the trailing spike must NOT be taken instead
{
    double trueRate = 48000 * (1 + 0.9e-6);
    var rx = new Receiver(48000, null) { AllowPcClockFallback = true, DebugPps = false };
    var logs = new List<string>(); rx.Log += m => logs.Add(m);
    var L = new float[2400]; var R = new float[2400];
    for (long n0 = 0; n0 < (long)(trueRate * 60); n0 += 2400)
    {
        for (int i = 0; i < 2400; i++)
        {
            double t = (n0 + i) / trueRate; long sec = (long)t; double ph = t - sec;
            double lead = sec % 7 == 6 ? -0.004 : -0.033;
            double y = lead * Math.Exp(-(ph - 0.100) / 0.002) * (ph >= 0.100 ? 1 : 0)
                     + 0.05 * Math.Exp(-(ph - 0.300) / 0.002) * (ph >= 0.300 ? 1 : 0);
            R[i] = (float)(y + 0.0005 * Gauss());
        }
        rx.Feed(L, R, 2400, n0 / trueRate);
    }
    Console.WriteLine($"Missed leading spikes: rejects/resyncs {logs.Count(l => l.Contains("rejected"))}, learned={rx.PolarityLearned}, negative={rx.PpsNegative}, rate {rx.MeasuredRate:0.0000} jitter {rx.EdgeJitterUs:0.0} us");
}
// 12) Spectrum line rate vs overlap: 30 s of audio, FFT 16384 at 48 kHz (0.341 s)
foreach (double ov in new[] { 0.0, 0.5, 0.75, 0.9375 })
{
    var rx = new Receiver(48000, null) { FftSize = 16384, SpectrumOverlap = ov, DebugPps = false };
    int lines = 0; rx.SpectrumLine += (_, _) => lines++;
    var L = new float[4800]; var R = new float[4800];
    for (int b = 0; b < 300; b++) rx.Feed(L, R, 4800, b * 0.1);
    double expectHop = Math.Max(16384 * (1 - ov), 48000 / 20.0);
    Console.WriteLine($"Overlap {ov:P2}: {lines} lines in 30 s (expected ~{(30 * 48000 - 16384) / expectHop + 1:0})");
}
// 13) Short pulse: leading (-) and trailing (+) spikes 7 samples apart, which one is bigger varies each second
{
    double trueRate = 48000 * (1 + 0.7e-6);
    var rx = new Receiver(48000, null) { AllowPcClockFallback = true, DebugPps = false };
    var L = new float[2400]; var R = new float[2400];
    var rr = new Random(13); double aLead = 0.019, aTrail = 0.019; long curSec = -1;
    for (long n0 = 0; n0 < (long)(trueRate * 90); n0 += 2400)
    {
        for (int i = 0; i < 2400; i++)
        {
            double t = (n0 + i) / trueRate; long sec = (long)t; double ph = t - sec;
            if (sec != curSec) { curSec = sec; aLead = 0.019 * (0.95 + 0.1 * rr.NextDouble()); aTrail = 0.019 * (0.95 + 0.1 * rr.NextDouble()); }
            double tl = ph - 0.100, tt = ph - (0.100 + 7 / 48000.0);
            double y = (tl >= 0 ? -aLead * Math.Exp(-tl / 0.00004) : 0) + (tt >= 0 ? aTrail * Math.Exp(-tt / 0.00004) : 0);
            R[i] = (float)(y + 0.0003 * Gauss());
        }
        rx.Feed(L, R, 2400, n0 / trueRate);
    }
    Console.WriteLine($"Short pulse, equal +/- spikes: learned={rx.PolarityLearned} negative={rx.PpsNegative} rate {rx.MeasuredRate:0.0000} (true {trueRate:0.0000}) jitter {rx.EdgeJitterUs:0.0} us");
}
// 14) Module identity replies
{
    void Feed(NmeaReader g, string l) => g.FeedBytes(System.Text.Encoding.ASCII.GetBytes(l + "\r\n"), 1);
    var a = new NmeaReader();
    Feed(a, Mtk.WithChecksum("GPTXT,01,01,02,MA=CASIC")); Feed(a, Mtk.WithChecksum("GPTXT,01,01,02,IC=AT6558R-5N-32-1C580901"));
    Feed(a, Mtk.WithChecksum("GPTXT,01,01,02,SW=URANUS5,V5.3.0.0"));
    Console.WriteLine("CASIC  -> " + a.Identity);
    var b = new NmeaReader(); Feed(b, Mtk.WithChecksum("PMTK705,AXN_3.8_3333_16070700,0000,MediaTek_3333,1.0"));
    Console.WriteLine("MTK    -> " + b.Identity);
    var c = new NmeaReader();
    var pl = new byte[100]; System.Text.Encoding.ASCII.GetBytes("7.03 (45969)").CopyTo(pl, 0); System.Text.Encoding.ASCII.GetBytes("00040007").CopyTo(pl, 30);
    System.Text.Encoding.ASCII.GetBytes("PROTVER 14.00").CopyTo(pl, 40); System.Text.Encoding.ASCII.GetBytes("GPS;SBAS").CopyTo(pl, 70);
    c.FeedBytes(Ubx.Frame(0x0A, 0x04, pl), 1);
    Console.WriteLine("u-blox -> " + c.Identity);
}
// 15) SiRF identity: the user's real reply to $PSRF125
{
    var d = new NmeaReader();
    d.FeedBytes(System.Text.Encoding.ASCII.GetBytes("$PSRF195,GSD4e_4.1.2-P1 R+ 11/15/2011 319-Nov 15 2011-23:04:55*13\r\n"), 1);
    d.FeedBytes(System.Text.Encoding.ASCII.GetBytes("$GPGGA,205641.146,,,,,0,00,50.0,,M,0.0,M,,0000*4A\r\n"), 1);
    Console.WriteLine("SiRF    -> " + d.Identity + "   | status: " + d.StatusText(1.2));
}
// 16) Estimator check: ideal baseband carrier + complex noise at a known S/N in 1 Hz
foreach (double snrTrue in new[] { 0.0, 10.0, 20.0, 30.0 })
{
    var st = new BasebandStore { CarrierHz = 2010 };
    var rn = new Random(16);
    double A = 1, f = 0.0123;                       // carrier offset 12.3 mHz
    double sigBin = Math.Sqrt(Math.Pow(10, -snrTrue / 10) * 100);   // per-bin noise so the 1 s mean has the target S/N
    for (long s = 0; s < 60; s++)
    {
        var iq = new float[200];
        for (int b = 0; b < 100; b++)
        {
            double t = s + (b + 0.5) / 100.0, ph = 2 * Math.PI * f * t;
            iq[2 * b] = (float)(A * Math.Cos(ph) + sigBin / Math.Sqrt(2) * Gauss());
            iq[2 * b + 1] = (float)(A * Math.Sin(ph) + sigBin / Math.Sqrt(2) * Gauss());
        }
        st.Put(s, iq);
    }
    st.MeasureOffset(0, 60, out double off, out double snr, out int used);
    Console.WriteLine($"Estimator check: true S/N {snrTrue,4:0.0} dB in 1 Hz -> measured {snr:0.0} dB, offset {off * 1000:0.00} mHz (true 12.30)");
}
// 17) List decoding gain near threshold: success rate, best path only vs list (L=2000), 8K19A 5 chars
if (Environment.GetEnvironmentVariable("LISTTEST") != null)
{
    var c = new EbNautCodec("8K19A", 5);
    var rl = new Random(17);
    double G() { double u1 = 1 - rl.NextDouble(), u2 = rl.NextDouble(); return Math.Sqrt(-2 * Math.Log(u1)) * Math.Cos(2 * Math.PI * u2); }
    var tx = c.EncodeSymbols("TEST1");
    double info = (c.LB - c.CrcLen) * 5.7 / 6;
    foreach (double eb in new[] { -1.0, 0.0, 1.0, 2.0 })
    {
        int trials = 30, okMl = 0, okList = 0, wrong = 0; long ms = 0;
        for (int k = 0; k < trials; k++)
        {
            double esn0 = Math.Pow(10, eb / 10) * info / c.Nsymbols, sg = Math.Sqrt(1 / (2 * esn0));
            var a = new Complex[c.Nsymbols];
            for (int i = 0; i < a.Length; i++) a[i] = tx[i] + new Complex(sg * G(), sg * G());
            var r = c.Decode(a);
            if (r.Success && r.Text == "TEST1") { okMl++; okList++; continue; }
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var rlst = c.DecodeList(a, 2000);
            ms += sw.ElapsedMilliseconds;
            if (rlst != null && rlst.Text == "TEST1") okList++;
            else if (rlst != null) wrong++;
        }
        Console.WriteLine($"List decoding gain: Eb/N0 {eb,4:0.0} dB  best-path {okMl}/{trials}  list {okList}/{trials}  false {wrong}  (list time {ms / Math.Max(1, trials - okMl)} ms avg)");
    }
}
// 18) Impulsive noise: 5% of symbols get 20x noise bursts; decode with/without amplitude normalisation
if (Environment.GetEnvironmentVariable("LISTTEST") != null)
{
    var c = new EbNautCodec("8K19A", 5);
    var ri = new Random(18);
    double G() { double u1 = 1 - ri.NextDouble(), u2 = ri.NextDouble(); return Math.Sqrt(-2 * Math.Log(u1)) * Math.Cos(2 * Math.PI * u2); }
    var tx = c.EncodeSymbols("TEST1");
    double info = (c.LB - c.CrcLen) * 5.7 / 6;
    foreach (double eb in new[] { 4.0, 6.0, 8.0 })
    {
        int trials = 30, okRaw = 0, okNorm = 0;
        for (int k = 0; k < trials; k++)
        {
            double esn0 = Math.Pow(10, eb / 10) * info / c.Nsymbols, sg = Math.Sqrt(1 / (2 * esn0));
            var a = new Complex[c.Nsymbols];
            for (int i = 0; i < a.Length; i++)
            {
                double s = ri.NextDouble() < 0.05 ? 20 * sg : sg;
                a[i] = tx[i] + new Complex(s * G(), s * G());
            }
            bool Ok(Complex[] x) { var r = c.Decode(x); if (r.Success) return r.Text == "TEST1"; var l = c.DecodeList(x, 2000); return l != null && l.Text == "TEST1"; }
            if (Ok(a)) okRaw++;
            if (Ok(EbNautCodec.Normalise(a, 1))) { }
            // per-symbol normalisation as ebnaut -a with a short window: big bursts are scaled down
            if (Ok(EbNautCodec.Normalise(a, 3))) okNorm++;
        }
        Console.WriteLine($"Impulsive noise: Eb/N0 {eb,4:0.0} dB (5% of symbols x20 noise)  no norm {okRaw}/{trials}  norm(3) {okNorm}/{trials}");
    }
}
// 19) Q65 full chain: q65sim 12 kHz WAV -> +37 ppm "soundcard" with PPS + NMEA -> Receiver -> Q65Runner -> jt9
if (Environment.GetEnvironmentVariable("Q65TEST") is string simWav)
{
    // read the 16-bit mono 12 kHz WAV written by q65sim
    var bytes = File.ReadAllBytes(simWav);
    int dataAt = 44; var sim = new float[(bytes.Length - dataAt) / 2];
    for (int i = 0; i < sim.Length; i++) sim[i] = BitConverter.ToInt16(bytes, dataAt + 2 * i) / 32768f;
    double trueRate = 48000 * (1 + 37e-6);
    long utcPeriod = 1_795_200_000 - (1_795_200_000 % 300);       // a UTC time on a 5-minute boundary
    long utcStart = utcPeriod - 25;                                // 25 s of lead-in for PPS lock + smoothing
    var nm = new NmeaReader(); var rx = new Receiver(48000, nm) { AllowPcClockFallback = false, DebugPps = false };
    double now = 0; rx.Clock = () => now;
    var q = new Q65Runner { Enabled = true, PeriodSec = 300, SubMode = "A", FreqHz = 2010, TolHz = 50, Depth = 3,
                            WorkDir = Path.Combine(Path.GetDirectoryName(simWav), "run"), KeepWav = true };
    var got = new List<string>();
    q.Log += m => Console.WriteLine("  q65: " + m);
    q.Decoded += (t, list) => { foreach (var d in list) got.Add($"{t:HH:mm} {d.SnrDb} dB dt {d.Dt} f {d.FreqHz} '{d.Message}'"); };
    rx.Q65 = q;
    var L = new float[2400]; var R = new float[2400]; long next = utcStart;
    double totalSec = 25 + 300 + 25;
    for (long n0 = 0; n0 < (long)(trueRate * totalSec); n0 += 2400)
    {
        for (int i = 0; i < 2400; i++)
        {
            double t = (n0 + i) / trueRate;                        // true seconds since utcStart
            double ts = (t - 25) * 12000;                          // position in the 12 kHz sim file
            double y = 0;
            int k = (int)Math.Floor(ts);
            if (k >= 1 && k + 2 < sim.Length)
            {
                double fr = ts - k, y0 = sim[k - 1], y1 = sim[k], y2 = sim[k + 1], y3 = sim[k + 2];
                y = (((-0.5 * y0 + 1.5 * y1 - 1.5 * y2 + 0.5 * y3) * fr + (y0 - 2.5 * y1 + 2 * y2 - 0.5 * y3)) * fr + (-0.5 * y0 + 0.5 * y2)) * fr + y1;
            }
            L[i] = (float)(0.3 * y);
            double ph = t - Math.Floor(t);
            R[i] = ph < 0.01 ? -0.4f : 0f;
        }
        double tEnd = (n0 + 2400) / trueRate; now = tEnd + 0.03;
        while (next - utcStart + 0.25 <= tEnd)
        {
            var dtm = DateTime.UnixEpoch.AddSeconds(next);
            string body = $"GPRMC,{dtm:HHmmss}.00,A,5130.0000,N,00010.0000,W,0.0,0.0,{dtm:ddMMyy},,,A";
            int cs = 0; foreach (char ch in body) cs ^= ch;
            nm.Parse($"${body}*{cs:X2}", next - utcStart + 0.25); next++;
        }
        rx.Feed(L, R, 2400, now);
    }
    for (int w = 0; w < 240 && (q.Busy || got.Count == 0); w++) Thread.Sleep(500);
    Console.WriteLine($"Q65 chain: {(got.Count == 0 ? "NO DECODE" : string.Join(" | ", got))}");
}
// 20) Two-lobe PPS: two negative lobes 21 samples apart, heights swap at random each second (user's NEO-6M log)
{
    double trueRate = 48000 * (1 + 1.7e-6);
    var rx = new Receiver(48000, null) { AllowPcClockFallback = true, DebugPps = false };
    var logs = new List<string>(); rx.Log += m => logs.Add(m);
    var L = new float[2400]; var R = new float[2400];
    var r2 = new Random(20); double a1 = 0.02, a2 = 0.02; long cur = -1;
    for (long n0 = 0; n0 < (long)(trueRate * 90); n0 += 2400)
    {
        for (int i = 0; i < 2400; i++)
        {
            double t = (n0 + i) / trueRate; long sec = (long)t; double ph = t - sec;
            if (sec != cur) { cur = sec; a1 = 0.016 + 0.008 * r2.NextDouble(); a2 = 0.016 + 0.008 * r2.NextDouble(); }
            double t1 = ph - 0.100, t2 = ph - (0.100 + 21 / 48000.0);
            double y = (t1 >= 0 ? -a1 * Math.Exp(-t1 / 0.00008) : 0) + (t2 >= 0 ? -a2 * Math.Exp(-t2 / 0.00008) : 0);
            R[i] = (float)(y + 0.0003 * Gauss());
        }
        rx.Feed(L, R, 2400, n0 / trueRate);
    }
    Console.WriteLine($"Two-lobe PPS: ignored {logs.Count(l => l.Contains("ignored"))}, resyncs {logs.Count(l => l.Contains("rejected"))}, rate {rx.MeasuredRate:0.0000} (true {trueRate:0.0000}), jitter {rx.EdgeJitterUs:0.0} us");
}
// 21) Ringing PPS burst (as on the user's scope): ~2.3 kHz ringing under a rise/decay envelope at each edge,
//     burst size varies +/-30% each second. Old threshold timing vs template correlation.
foreach (bool tpl in new[] { false, true })
{
    double trueRate = 48000 * (1 + 0.7e-6);
    var rx = new Receiver(48000, null) { AllowPcClockFallback = true, DebugPps = false, UseTemplateTiming = tpl };
    var logs = new List<string>(); rx.Log += m => logs.Add(m);
    var L = new float[2400]; var R = new float[2400];
    var r3 = new Random(21); double amp = 0.02; long cur = -1;
    for (long n0 = 0; n0 < (long)(trueRate * 120); n0 += 2400)
    {
        for (int i = 0; i < 2400; i++)
        {
            double t = (n0 + i) / trueRate; long sec = (long)t; double ph = t - sec;
            if (sec != cur) { cur = sec; amp = 0.02 * (0.7 + 0.6 * r3.NextDouble()); }
            double y = 0;
            foreach (var (t0, sgn) in new[] { (0.100, -1.0), (0.200, 1.0) })      // leading and trailing edge bursts
            {
                double d = ph - t0;
                if (d >= 0 && d < 0.01)
                    y += sgn * amp * (1 - Math.Exp(-d / 0.0012)) * Math.Exp(-d / 0.002) * Math.Sin(2 * Math.PI * 2300 * d) * 6;
            }
            R[i] = (float)(y + 0.0004 * Gauss());
        }
        rx.Feed(L, R, 2400, n0 / trueRate);
    }
    Console.WriteLine($"Ringing PPS ({(tpl ? "template" : "threshold")}): ignored {logs.Count(l => l.Contains("ignored"))}, resyncs {logs.Count(l => l.Contains("rejected"))}, rate {rx.MeasuredRate:0.0000} (true {trueRate:0.0000}), jitter {rx.EdgeJitterUs:0.0} us");
}
// 22) Beacon crosstalk: 2010 Hz tone leaking into the PPS channel at 0.5x and 1x the pulse height
foreach (double xt in new[] { 0.0, 0.01, 0.02 })
foreach (bool hp in new[] { false, true })
{
    double trueRate = 48000 * (1 + 0.7e-6);
    var rx = new Receiver(48000, null) { AllowPcClockFallback = true, DebugPps = false, PpsHighPass = hp };
    rx.CarrierHz = 2010;
    var logs = new List<string>(); rx.Log += m => logs.Add(m);
    var L = new float[2400]; var R = new float[2400];
    var r4 = new Random(22);
    for (long n0 = 0; n0 < (long)(trueRate * 120); n0 += 2400)
    {
        for (int i = 0; i < 2400; i++)
        {
            double t = (n0 + i) / trueRate; long sec = (long)t; double ph = t - sec;
            double y = 0;
            foreach (var (t0, sgn) in new[] { (0.100, -1.0), (0.200, 1.0) })
            { double d = ph - t0; if (d >= 0 && d < 0.003) y += sgn * 0.02 * Math.Exp(-d / 0.00008); }
            double beacon = 0.05 * Math.Sin(2 * Math.PI * 2010 * t);                      // beacon on the left channel
            L[i] = (float)(beacon + 0.002 * Gauss());
            double tl = t - 3 / 48000.0;                                                  // leak: scaled, 3 samples late
            y += xt / 0.05 * 0.05 * Math.Sin(2 * Math.PI * 2010 * tl);
            R[i] = (float)(y + 0.0004 * Gauss());
        }
        rx.Feed(L, R, 2400, n0 / trueRate);
    }
    Console.WriteLine($"Beacon crosstalk {xt:0.00} ({(hp ? "canceller on " : "canceller off")}): ignored {logs.Count(l => l.Contains("ignored"))}, resyncs {logs.Count(l => l.Contains("rejected"))}, rate {rx.MeasuredRate:0.0000} (true {trueRate:0.0000}), jitter {rx.EdgeJitterUs:0.0} us");
}
// 23) Decimated spectrum: 2010.000 Hz tone, LO 2000 Hz, card +37 ppm with PPS + NMEA; peak must be at 2010 Hz
foreach (var (D, N) in new[] { (4, 16384), (48, 4096), (480, 1024) })
{
    double fc = 2010.0, trueRate = 48000 * (1 + 37e-6);
    long utc0 = 1_700_000_000;
    var nm = new NmeaReader(); var rx = new Receiver(48000, nm) { AllowPcClockFallback = false, DebugPps = false };
    double now = 0; rx.Clock = () => now; rx.CarrierHz = double.Parse(Environment.GetEnvironmentVariable("DECLO") ?? "2000"); rx.PpsHighPass = Environment.GetEnvironmentVariable("NONOTCH") == null; rx.Decimation = D; rx.DecFftSize = N; rx.SpectrumOverlap = 0.5;
    float[] last = null; double lhz = 0, lstart = 0; int lines = 0;
    rx.DecimatedLine += (db, hz, st) => { last = db; lhz = hz; lstart = st; lines++; };
    var L = new float[2400]; var R = new float[2400]; long next = utc0; var rg = new Random(23);
    double secs = 20 + N * D / 48000.0 * 1.6;
    for (long n0 = 0; n0 < (long)(trueRate * secs); n0 += 2400)
    {
        for (int i = 0; i < 2400; i++)
        {
            double t = (n0 + i) / trueRate, ph = t - Math.Floor(t);
            R[i] = ph < 0.01 ? -0.4f : 0f;
            L[i] = (float)(0.05 * Math.Cos(2 * Math.PI * ((fc * t) % 1.0)) + (Environment.GetEnvironmentVariable("NONOISE") != null ? 0 : 0.05) * Gauss());
        }
        double tEnd = (n0 + 2400) / trueRate; now = tEnd + 0.03;
        while (next - utc0 + 0.25 <= tEnd)
        {
            var dt = DateTime.UnixEpoch.AddSeconds(next);
            string body = $"GPRMC,{dt:HHmmss}.00,A,5130.0000,N,00010.0000,W,0.0,0.0,{dt:ddMMyy},,,A";
            int cs = 0; foreach (char ch in body) cs ^= ch;
            nm.Parse($"${body}*{cs:X2}", next - utc0 + 0.25); next++;
        }
        rx.Feed(L, R, 2400, now);
    }
    if (last == null) { Console.WriteLine($"Decimated spectrum D={D}: NO LINES"); continue; }
    { int kp = 1; for (int j = 1; j < last.Length - 1; j++) if (last[j] > last[kp]) kp = j;
      Console.WriteLine($"   D={D} peak bin {kp} (expect {((fc - rx.CarrierHz) / lhz) + N / 2.0:0.00}, Fs {rx.MeasuredRate:0.0000}, jitter {rx.EdgeJitterUs:0.0} us): " + string.Join(" ", Enumerable.Range(kp - 3, 7).Select(j => last[j].ToString("0.0")))); }
    int k = 1; for (int j = 1; j < last.Length - 1; j++) if (last[j] > last[k]) k = j;
    double d = 0.5 * (last[k - 1] - last[k + 1]) / (last[k - 1] - 2 * last[k] + last[k + 1]);
    double f = lstart + (k + d) * lhz;
    var sorted = last.OrderBy(x => x).ToArray();
    Console.WriteLine($"Decimated spectrum D={D,3} N={N,5}: span {lhz * N:0.#} Hz ({lstart:0.#}..{lstart + lhz * N:0.#}), bin {lhz * 1000:0.##} mHz, {lines} lines, peak {f:0.0000} Hz, {last[k] - sorted[N / 2]:0} dB above median");
}
// 24) Residual ~2 kHz on the PPS channel that the canceller can't remove (not on the left channel), square pulses
foreach (double xt in new[] { 0.003, 0.006 })
{
    double trueRate = 48000 * (1 + 0.7e-6);
    var rx = new Receiver(48000, null) { AllowPcClockFallback = true, DebugPps = false };
    var logs = new List<string>(); rx.Log += m => logs.Add(m);
    var L = new float[2400]; var R = new float[2400];
    double hp = 0, prev = 0, a = 1 / (1 + 2 * Math.PI * 20 / 48000);
    for (long n0 = 0; n0 < (long)(trueRate * 150); n0 += 2400)
    {
        for (int i = 0; i < 2400; i++)
        {
            double t = (n0 + i) / trueRate, ph = t - Math.Floor(t);
            double inp = ph < 0.1 ? -0.03 : 0;                              // 100 ms pulse, AC coupled (20 Hz)
            hp = a * (hp + inp - prev); prev = inp;
            R[i] = (float)(hp + xt * Math.Sin(2 * Math.PI * 2010.3 * t + 0.4) + 0.0004 * Gauss());
            L[i] = (float)(0.002 * Gauss());
        }
        rx.Feed(L, R, 2400, n0 / trueRate);
    }
    Console.WriteLine($"Residual 2 kHz {xt:0.000} (pulse 0.03): ignored {logs.Count(l => l.Contains("ignored"))}, resyncs {logs.Count(l => l.Contains("rejected"))}, rate {rx.MeasuredRate:0.0000} (true {trueRate:0.0000}), jitter {rx.EdgeJitterUs:0.0} us");
}
// 25) Decimated stability: steady tone, no noise; every line should have the same peak level/frequency
if (Environment.GetEnvironmentVariable("DECSTAB") != null)
{
    int D = int.Parse(Environment.GetEnvironmentVariable("DECSTAB")), N = 1024;
    double fc = 2010.3, trueRate = 48000 * (1 + 1e-6);
    long utc0 = 1_700_000_000;
    var nm = new NmeaReader(); var rx = new Receiver(48000, nm) { AllowPcClockFallback = false, DebugPps = false };
    double now = 0; rx.Clock = () => now; rx.CarrierHz = 2010; rx.Decimation = D; rx.DecFftSize = N; rx.SpectrumOverlap = 0.75;
    var rows = new List<string>(); double tFeed = 0;
    rx.DecimatedLine += (db, hz, st) =>
    {
        int k = 1; for (int j = 1; j < db.Length - 1; j++) if (db[j] > db[k]) k = j;
        double d = 0.5 * (db[k - 1] - db[k + 1]) / (db[k - 1] - 2 * db[k] + db[k + 1]);
        var s = db.OrderBy(x => x).ToArray();
        rows.Add($"t={tFeed,6:0.00}s  peak {st + (k + d) * hz:0.0000} Hz  {db[k]:0.00} dB  floor {s[N / 2]:0.0} dB");
    };
    var L = new float[2400]; var R = new float[2400]; long next = utc0;
    for (long n0 = 0; n0 < (long)(trueRate * 60); n0 += 2400)
    {
        for (int i = 0; i < 2400; i++)
        {
            double t = (n0 + i) / trueRate, ph = t - Math.Floor(t);
            R[i] = ph < 0.01 ? -0.4f : 0f;
            L[i] = (float)(0.05 * Math.Cos(2 * Math.PI * ((fc * t) % 1.0)));
        }
        double tEnd = (n0 + 2400) / trueRate; now = tEnd + 0.03; tFeed = tEnd;
        while (next - utc0 + 0.25 <= tEnd)
        {
            var dt = DateTime.UnixEpoch.AddSeconds(next);
            string body = $"GPRMC,{dt:HHmmss}.00,A,5130.0000,N,00010.0000,W,0.0,0.0,{dt:ddMMyy},,,A";
            int cs = 0; foreach (char ch in body) cs ^= ch;
            nm.Parse($"${body}*{cs:X2}", next - utc0 + 0.25); next++;
        }
        rx.Feed(L, R, 2400, now);
    }
    Console.WriteLine($"Decimated stability D={D}: {rows.Count} lines");
    foreach (var r in rows.Take(14)) Console.WriteLine("  " + r);
}
// 26) RC-shaped 2 ms PPS (as vlfrx-tools recommends): edge timing vs centroid timing, with/without 2 kHz residue
foreach (double xt in new[] { 0.0, 0.01 })
foreach (bool cen in new[] { false, true })
{
    double trueRate = 48000 * (1 + 0.7e-6);
    var rx = new Receiver(48000, null) { AllowPcClockFallback = true, DebugPps = Environment.GetEnvironmentVariable("CENDBG") != null && cen && xt == 0, PpsCentroid = cen, PpsHighPass = Environment.GetEnvironmentVariable("NOCANCEL") == null };
    var logs = new List<string>(); rx.Log += m => logs.Add(m);
    var L = new float[2400]; var R = new float[2400];
    double s1 = 0, s2 = 0, hpv = 0, hpx = 0;
    double ta = Math.Exp(-1 / (48000 * 0.0005));                     // two RC poles, tau = 0.5 ms
    double ah = 1 / (1 + 2 * Math.PI * 20 / 48000);                  // soundcard AC coupling, 20 Hz
    var res = new List<double>();
    for (long n0 = 0; n0 < (long)(trueRate * 120); n0 += 2400)
    {
        for (int i = 0; i < 2400; i++)
        {
            double t = (n0 + i) / trueRate, ph = t - Math.Floor(t);
            // exact analogue response (sub-sample timing) of a 2 ms pulse through two RC poles, tau 0.5 ms
            double Step(double x) => x <= 0 ? 0 : 1 - (1 + x) * Math.Exp(-x);
            double tau = 0.0005;
            double y = 0.3 * (Step(ph / tau) - Step((ph - 0.002) / tau));
            if (ph > 0.9) y += 0.3 * (Step((ph - 1) / tau) - Step((ph - 1.002) / tau));   // next pulse onset
            R[i] = (float)(y + xt * Math.Sin(2 * Math.PI * 2010.3 * t) + (Environment.GetEnvironmentVariable("NONOISE") != null ? 0 : 0.0005) * Gauss());
            L[i] = (float)(0.002 * Gauss());
        }
        rx.Feed(L, R, 2400, n0 / trueRate);
    }
    if (rx.DebugPps) foreach (var l in logs.Where(l => l.Contains("dbg")).Take(8)) Console.WriteLine("    " + l);
    Console.WriteLine($"RC-shaped PPS, residue {xt:0.00} ({(cen ? "centroid" : "edge    ")}): ignored {logs.Count(l => l.Contains("ignored"))}, resyncs {logs.Count(l => l.Contains("rejected"))}, rate {rx.MeasuredRate:0.00000} (true {trueRate:0.00000}), jitter {rx.EdgeJitterUs:0.00} us");
}