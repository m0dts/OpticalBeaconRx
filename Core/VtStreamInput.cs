using System.Collections.Concurrent;
using System.Net.Sockets;

namespace OpticalBeaconRx.Core;

/// <summary>
/// TCP client for a vlfrx-tools stream that is already timestamped against UTC (e.g. by vttime on the server).
/// Two formats are recognised automatically from the first bytes:
///  - vtvorbis output: an Ogg container holding Vorbis audio plus a VT timestamp logical stream
///    (VT_OGG_HDR magic 0x1996c3a3, VT_OGG_BLK magic 0x4f60f817: frame position, secs, nsec, srcal).
///  - raw vtcat/VT stream: VT_BLOCK packets (magic 27859, 48-byte header: flags, bsize, chans, rate,
///    secs, nsec, valid, frames, spare, srcal) each followed by bsize frames of samples.
/// Delivers one channel as float blocks together with the UTC time of the block's first sample and the
/// actual sample rate (nominal x srcal). Reconnects every 5 s if the connection drops.
/// </summary>
public sealed class VtStreamInput : IDisposable
{
    /// <summary>(samples, count, UTC seconds of samples[0], actual sample rate, stream break before this block)</summary>
    public event Action<float[], int, double, double, bool> Data;
    public event Action<string> Log;

    public string Host { get; }
    public int Port { get; }
    public int Channel { get; set; }          // which channel of the stream carries the signal (0 = first)
    public string Format { get; private set; } = "";
    public int SampleRate { get; private set; }
    public int Channels { get; private set; }
    public bool Connected { get; private set; }
    public long BlocksIn { get; private set; }

    Thread _thread; volatile bool _stop; TcpClient _tcp;

    public VtStreamInput(string host, int port) { Host = host; Port = port; }

    public static bool TryParse(string s, out string host, out int port)
    {
        host = null; port = 0;
        if (string.IsNullOrWhiteSpace(s)) return false;
        int i = s.LastIndexOf(':');
        if (i <= 0 || !int.TryParse(s[(i + 1)..], out port) || port <= 0 || port > 65535) return false;
        host = s[..i].Trim();
        return host.Length > 0;
    }

    /// <summary>Connect once and read the stream header so the caller knows the sample rate before starting.</summary>
    public static (string format, int rate, int chans) Probe(string host, int port, int timeoutMs = 5000)
    {
        using var tcp = new TcpClient();
        var ct = tcp.ConnectAsync(host, port); ct.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
        if (!ct.Wait(timeoutMs)) throw new TimeoutException($"no answer from {host}:{port}");
        var ns = tcp.GetStream(); ns.ReadTimeout = timeoutMs;
        var head = new byte[48];
        ReadExact(ns, head, 0, 4);
        if (head[0] == 'O' && head[1] == 'g' && head[2] == 'g' && head[3] == 'S')
        {
            // first page is the VT header (BOS) or the Vorbis id header; read up to the first few pages
            var r = new OggReader(ns, head);
            int rate = 0, chans = 0;
            for (int k = 0; k < 6 && rate == 0; k++)
            {
                var pg = r.NextPage();
                if (pg == null) break;
                foreach (var pk in pg.Value.packets)
                {
                    if (pk.Length >= 16 && BitConverter.ToUInt32(pk, 0) == 0x1996c3a3) { chans = BitConverter.ToInt32(pk, 4); rate = BitConverter.ToInt32(pk, 8); }
                    else if (pk.Length >= 16 && pk[0] == 1 && pk[1] == 'v' && pk[2] == 'o') { chans = pk[11]; rate = BitConverter.ToInt32(pk, 12); }
                }
            }
            return ("vtvorbis (Ogg/Vorbis)", rate, chans);
        }
        ReadExact(ns, head, 4, 44);
        if (BitConverter.ToInt32(head, 0) != 27859) throw new InvalidDataException("not a vlfrx-tools stream (neither Ogg nor VT block header)");
        return ($"raw VT ({FormatName(BitConverter.ToUInt32(head, 4))})", BitConverter.ToInt32(head, 16), BitConverter.ToInt32(head, 12));
    }

    public void Start()
    {
        _stop = false;
        _thread = new Thread(Run) { IsBackground = true, Name = "VT stream", Priority = ThreadPriority.AboveNormal };
        _thread.Start();
    }

    public void Stop()
    {
        _stop = true;
        try { _tcp?.Close(); } catch { }
        _thread?.Join(3000);
        _thread = null;
    }

    public void Dispose() => Stop();

    void Run()
    {
        bool first = true;
        while (!_stop)
        {
            try
            {
                _tcp = new TcpClient { ReceiveBufferSize = 1 << 20 };
                var ct = _tcp.ConnectAsync(Host, Port); ct.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                if (!ct.Wait(5000)) throw new TimeoutException("connect timed out");
                var ns = _tcp.GetStream(); ns.ReadTimeout = 15000;
                Connected = true;
                Log?.Invoke($"Connected to {Host}:{Port}");
                var head = new byte[48];
                ReadExact(ns, head, 0, 4);
                if (head[0] == 'O' && head[1] == 'g' && head[2] == 'g' && head[3] == 'S') RunOgg(ns, head, !first);
                else { ReadExact(ns, head, 4, 44); RunRaw(ns, head, !first); }
            }
            catch (Exception ex) when (!_stop)
            {
                Log?.Invoke($"Stream {Host}:{Port}: {ex.Message} - retrying in 5 s");
            }
            catch { }
            finally { Connected = false; try { _tcp?.Close(); } catch { } }
            first = false;
            for (int i = 0; i < 50 && !_stop; i++) Thread.Sleep(100);
        }
    }

    // ---------------- raw VT blocks ----------------

    static string FormatName(uint flags) => (flags & 0x0E) switch { 0 => "float8", 2 => "float4", 4 => "int1", 6 => "int2", 8 => "int4", _ => $"flags {flags:X}" };

    void RunRaw(NetworkStream ns, byte[] head, bool brk)
    {
        uint flags = BitConverter.ToUInt32(head, 4);
        int bsize = BitConverter.ToInt32(head, 8), chans = BitConverter.ToInt32(head, 12), rate = BitConverter.ToInt32(head, 16);
        int fmt = (int)(flags & 0x0E);
        int bps = fmt switch { 0 => 8, 2 => 4, 4 => 1, 6 => 2, 8 => 4, _ => throw new InvalidDataException($"unknown sample format flags {flags:X}") };
        if ((flags & 1) != 0) throw new InvalidDataException("stream has relative timestamps (not UTC)");
        if (bsize <= 0 || bsize > 1 << 20 || chans <= 0 || chans > 64) throw new InvalidDataException("bad VT block header");
        SampleRate = rate; Channels = chans; Format = $"raw VT {FormatName(flags)}, {chans} ch, {rate} Hz, {bsize} frames/block";
        Log?.Invoke("Stream format: " + Format);
        int ch = Math.Clamp(Channel, 0, chans - 1);
        var data = new byte[bsize * chans * bps];
        var outBuf = new float[bsize];
        while (!_stop)
        {
            ReadExact(ns, data, 0, data.Length);
            if (BitConverter.ToInt32(head, 0) != 27859) throw new InvalidDataException("lost block sync");
            uint secs = BitConverter.ToUInt32(head, 20), nsec = BitConverter.ToUInt32(head, 24);
            int valid = BitConverter.ToInt32(head, 28), frames = BitConverter.ToInt32(head, 32);
            double srcal = BitConverter.ToDouble(head, 40);
            if (frames <= 0 || frames > bsize) frames = bsize;
            if (srcal <= 0.5 || srcal > 2) srcal = 1;
            for (int i = 0; i < frames; i++)
            {
                int o = (i * chans + ch) * bps;
                outBuf[i] = fmt switch
                {
                    0 => (float)BitConverter.ToDouble(data, o),
                    2 => BitConverter.ToSingle(data, o),
                    4 => (sbyte)data[o] / 127f,
                    6 => BitConverter.ToInt16(data, o) / 32767f,
                    _ => (float)(BitConverter.ToInt32(data, o) / 2147483647.0),
                };
            }
            BlocksIn++;
            if (valid != 0) Data?.Invoke(outBuf, frames, secs + nsec * 1e-9, rate * srcal, brk);
            brk = valid == 0;
            ReadExact(ns, head, 0, 48);   // next header
        }
    }

    // ---------------- Ogg: Vorbis audio + VT timestamp stream ----------------

    void RunOgg(NetworkStream ns, byte[] first4, bool brk)
    {
        var ogg = new OggReader(ns, first4);
        var pipe = new PipeStream();
        var ts = new ConcurrentQueue<(long posn, double t, double srcal)>();
        int tsSerial = -1, vSerial = -1; int rate = 0, chans = 0;
        Exception decodeError = null;

        // Decoder thread: NVorbis reads the Vorbis pages (forward only) from the pipe.
        var dec = new Thread(() =>
        {
            try
            {
                using var vr = new NVorbis.VorbisReader(pipe, false);
                int vch = vr.Channels; int vrate = vr.SampleRate;
                int ch = Math.Clamp(Channel, 0, vch - 1);
                var inter = new float[4096 * vch]; var mono = new float[4096];
                long frame = 0; (long posn, double t, double srcal) cur = (-1, 0, 1); bool b = brk;
                while (!_stop)
                {
                    int got = vr.ReadSamples(inter, 0, inter.Length);
                    if (got <= 0) break;
                    int nf = got / vch;
                    for (int i = 0; i < nf; i++) mono[i] = inter[i * vch + ch];
                    // newest timestamp at or before this block's first frame; wait briefly if it hasn't arrived yet
                    for (int w = 0; w < 200; w++)
                    {
                        while (ts.TryPeek(out var nx) && nx.posn <= frame) { ts.TryDequeue(out cur); }
                        if (cur.posn >= 0 || _stop) break;
                        Thread.Sleep(10);
                    }
                    if (cur.posn >= 0)
                    {
                        double r = vrate * cur.srcal;
                        Data?.Invoke(mono, nf, cur.t + (frame - cur.posn) / r, r, b);
                        b = false;
                    }
                    frame += nf;
                    BlocksIn++;
                }
            }
            catch (Exception ex) { decodeError = ex; }
            finally { pipe.Fail(); }
        }) { IsBackground = true, Name = "Vorbis decode" };

        bool decStarted = false;
        try
        {
            while (!_stop)
            {
                if (decodeError != null) throw new IOException("Vorbis decode: " + decodeError.Message);
                var p = ogg.NextPage() ?? throw new EndOfStreamException("stream ended");
                if (p.bos)
                {
                    var pk = p.packets.Count > 0 ? p.packets[0] : Array.Empty<byte>();
                    if (pk.Length >= 16 && BitConverter.ToUInt32(pk, 0) == 0x1996c3a3) { tsSerial = p.serial; chans = BitConverter.ToInt32(pk, 4); rate = BitConverter.ToInt32(pk, 8); }
                    else if (pk.Length >= 7 && pk[0] == 1 && pk[1] == 'v' && pk[2] == 'o' && pk[3] == 'r') vSerial = p.serial;
                }
                if (p.serial == tsSerial)
                {
                    foreach (var pk in p.packets)
                        if (pk.Length >= 40 && BitConverter.ToUInt32(pk, 0) == 0x4f60f817)
                        {
                            long posn = (long)BitConverter.ToUInt64(pk, 8);
                            uint secs = BitConverter.ToUInt32(pk, 24), nsec = BitConverter.ToUInt32(pk, 28);
                            double srcal = BitConverter.ToDouble(pk, 32);
                            if (srcal <= 0.5 || srcal > 2) srcal = 1;
                            ts.Enqueue((posn, secs + nsec * 1e-9, srcal));
                        }
                }
                else if (p.serial == vSerial)
                {
                    pipe.Write(p.raw, 0, p.raw.Length);
                    if (!decStarted)
                    {
                        SampleRate = rate; Channels = chans;
                        Format = $"vtvorbis (Ogg/Vorbis), {chans} ch, {rate} Hz";
                        Log?.Invoke("Stream format: " + Format);
                        dec.Start(); decStarted = true;
                    }
                }
            }
        }
        finally
        {
            pipe.Fail();
            if (decStarted) dec.Join(2000);
        }
    }

    static void ReadExact(Stream s, byte[] b, int off, int n)
    {
        while (n > 0)
        {
            int k = s.Read(b, off, n);
            if (k <= 0) throw new EndOfStreamException("connection closed");
            off += k; n -= k;
        }
    }

    /// <summary>Minimal Ogg page reader: returns each page's raw bytes and its completed packets.</summary>
    sealed class OggReader
    {
        readonly Stream _s; byte[] _pending4;
        readonly Dictionary<int, MemoryStream> _partial = new();
        public OggReader(Stream s, byte[] first4) { _s = s; _pending4 = first4.Take(4).ToArray(); }

        public (int serial, bool bos, byte[] raw, List<byte[]> packets)? NextPage()
        {
            var h = new byte[27];
            if (_pending4 != null) { Array.Copy(_pending4, h, 4); _pending4 = null; ReadExact(_s, h, 4, 23); }
            else ReadExact(_s, h, 0, 27);
            if (h[0] != 'O' || h[1] != 'g' || h[2] != 'g' || h[3] != 'S') throw new InvalidDataException("lost Ogg sync");
            int nseg = h[26];
            var lace = new byte[nseg]; ReadExact(_s, lace, 0, nseg);
            int len = 0; foreach (var l in lace) len += l;
            var body = new byte[len]; ReadExact(_s, body, 0, len);
            int serial = BitConverter.ToInt32(h, 14); bool bos = (h[5] & 2) != 0, cont = (h[5] & 1) != 0;
            var raw = new byte[27 + nseg + len];
            Array.Copy(h, raw, 27); Array.Copy(lace, 0, raw, 27, nseg); Array.Copy(body, 0, raw, 27 + nseg, len);

            var packets = new List<byte[]>();
            if (!_partial.TryGetValue(serial, out var ms) || !cont) { ms = new MemoryStream(); _partial[serial] = ms; }
            int pos = 0;
            foreach (var l in lace)
            {
                ms.Write(body, pos, l); pos += l;
                if (l < 255) { packets.Add(ms.ToArray()); ms.SetLength(0); }
            }
            return (serial, bos, raw, packets);
        }
    }

    /// <summary>Blocking single-producer/single-consumer byte pipe (forward-only, not seekable).</summary>
    sealed class PipeStream : Stream
    {
        readonly BlockingCollection<byte[]> _q = new(256);
        byte[] _cur; int _pos; volatile bool _failed;
        public void Fail() { _failed = true; _q.CompleteAdding(); }
        public override void Write(byte[] buffer, int offset, int count)
        {
            if (_failed) throw new IOException("decoder stopped");
            var c = new byte[count]; Array.Copy(buffer, offset, c, 0, count);
            try { _q.Add(c); } catch (InvalidOperationException) { throw new IOException("decoder stopped"); }
        }
        public override int Read(byte[] buffer, int offset, int count)
        {
            while (_cur == null || _pos >= _cur.Length)
            {
                if (!_q.TryTake(out _cur, 500)) { if (_q.IsCompleted) return 0; continue; }
                _pos = 0;
            }
            int n = Math.Min(count, _cur.Length - _pos);
            Array.Copy(_cur, _pos, buffer, offset, n); _pos += n;
            return n;
        }
        public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long o, SeekOrigin s) => throw new NotSupportedException();
        public override void SetLength(long v) => throw new NotSupportedException();
    }
}
