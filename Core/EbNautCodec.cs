using System.Numerics;
using System.Threading.Tasks;

namespace OpticalBeaconRx.Core;

/// <summary>
/// Port of the EbNaut coding layer (ebnaut.c v1.1 by Paul Nicholson):
/// 6-bit source coding, CRC, convolutional code, block interleave, soft Viterbi.
/// </summary>
public sealed class EbNautCodec
{
    public static readonly (string Alias, string Polys)[] PolyList =
    {
        ("1K0", "1"),
        ("2K3A", "7,5"), ("2K4A", "0xd,0xf"), ("2K5A", "0x13,0x1d"), ("2K6A", "0x2b,0x3d"),
        ("2K7A", "0x5b,0x79"), ("2K8A", "0xa7,0xf9"), ("2K9A", "0x131,0x1eb"), ("2K10A", "0x277,0x365"),
        ("2K11A", "0x4dd,0x7b1"), ("2K12A", "04335,05723"), ("2K13A", "010533,017661"), ("2K13B", "011651,014677"),
        ("2K14A", "021675,027123"), ("2K14B", "026651,036477"), ("2K15A", "047244,065231"), ("2K15B", "046253,077361"),
        ("2K16A", "0514576,0715022"), ("2K16B", "0114727,0176121"), ("2K17A", "0207225,0330747"),
        ("2K17B", "0213631,0353323"), ("2K18A", "0507517,0654315"), ("2K21A", "05016515,06770547"),
        ("2K23A", "051202215,066575563"),
        ("3K3A", "5,7,7"), ("3K4A", "013,015,017"), ("3K5A", "025,033,037"), ("3K6A", "047,053,075"),
        ("3K7A", "0x5b,0x65,0x7d"), ("3K8A", "0225,0331,0367"), ("3K9A", "0557,0663,0711"),
        ("3K10A", "01117,01365,01633"), ("3K11A", "02353,02671,03175"), ("3K12A", "04767,05723,06265"),
        ("3K13A", "010533,010675,017661"), ("3K14A", "021645,035661,037133"),
        ("4K13A", "011145,012477,015537,016727"), ("4K14A", "021113,023175,035527,035537"),
        ("4K15A", "046321,051271,063667,070535"), ("4K15B", "050575,051447,056533,066371"),
        ("4K16A", "0123175,0135233,0156627,0176151"), ("4K17A", "0235433,0247631,0264335,0311727"),
        ("4K19A", "01122645,01373343,01531175,01634157"), ("4K21A", "04542365,05342433,06347677,07232671"),
        ("4K23A", "022346335,024275433,035520777,036271251"),
        ("4K25A", "0106042635,0125445117,0152646773,0167561761"),
        ("8K17A", "0222537,0226345,0255077,0267667,0306347,0315117,0326721,0372751"),
        ("8K19A", "01154451,01214561,01221517,01226537,01276775,01523533,01543563,01632737"),
        ("8K21A", "04470745,04714453,05175161,05366615,06375351,06752427,06775363,07310533"),
        ("8K23A", "023372665,024534765,025561775,027325743,031716223,032210543,035451321,036744713"),
        ("8K25A", "0105341521,0111747353,0114371121,0122355637,0134552773,0150627331,0164507577,0172554315"),
        ("16K19A", "01047113,01072363,01131677,01153145,01214573,01306665,01334255,01346335,01456535,01555113,01676751,01723045,01737471,01743251,01761527,01765237"),
        ("16K21A", "04232547,04505631,05114365,05234555,05275577,05333523,05634353,05663763,05735521,06110751,06273753,06523067,06723455,07454677,07647511,07710617"),
        ("16K23A", "021570463,022334751,023471145,023564713,024225255,025336745,026522675,030653713,030664223,031367237,032361377,033355313,036377267,037212147,037352421,037553071"),
        ("16K25A", "0104722251,0107672671,0122541663,0122545535,0123470447,0125364663,0131553555,0131615665,0145114761,0145522105,0146174323,0157705733,0162370765,0166576517,0167572771,0176274217"),
    };

    static readonly ulong[] CrcList =
    {
        0x1, 0x3, 0x7, 0xb, 0x13, 0x2b, 0x47, 0xe5, 0x137, 0x279, 0x537, 0x9eb, 0x149f, 0x216f, 0x46e3,
        0xb48f, 0x11021, 0x2ed4f, 0x4d47b, 0xa3af3, 0x13ab0f, 0x2caea3, 0x5b9d23, 0x96f3a3, 0x16e7d23,
        0x252399f, 0x4a3ecd7, 0xcb7aa27, 0x19e2372b, 0x2bc2cb4d, 0x453be359, 0x8dcad4f9, 0x1741b8cd7
    };

    public int Nchars { get; }
    public int CrcLen { get; }
    public int QK { get; }          // constraint length
    public int QD { get; }          // output bits per input bit
    public uint[] QP { get; }
    public int LB { get; }          // info + crc bits
    public int Nsymbols { get; }
    public int IW { get; }

    public EbNautCodec(string polysOrAlias, int nchars, int crcLen = 16)
    {
        string p = polysOrAlias.Trim();
        foreach (var e in PolyList)
            if (string.Equals(e.Alias, p, StringComparison.OrdinalIgnoreCase)) { p = e.Polys; break; }

        var list = new List<uint>();
        int qk = 0;
        foreach (var tok in p.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            uint poly = ParseCInt(tok.Trim());
            list.Add(poly);
            int i = 0; uint t = poly;
            do { t >>= 1; i++; } while (t != 0);
            if (i > qk) qk = i;
        }
        if (list.Count == 0 || list.Count > 16) throw new ArgumentException("bad polynomial set");
        if (crcLen < 0 || crcLen > 32) throw new ArgumentException("CRC length 0..32");
        QP = list.ToArray(); QD = QP.Length; QK = qk;
        Nchars = nchars; CrcLen = crcLen;
        LB = Nchars * 6 + CrcLen;
        Nsymbols = QD * (LB + QK - 1);
        IW = (int)Math.Ceiling(Math.Sqrt(Nsymbols));
    }

    static uint ParseCInt(string s)
    {
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) return Convert.ToUInt32(s[2..], 16);
        if (s.Length > 1 && s[0] == '0') return Convert.ToUInt32(s[1..], 8);
        return uint.Parse(s);
    }

    // ---------------- Source coding ----------------

    public static int EncodeChar(char c)
    {
        c = char.ToUpperInvariant(c);
        if (c >= 42 && c <= 59) return c - 42;
        if (c >= 63 && c <= 90) return c - 42;
        return c switch { '!' => 18, '=' => 19, '&' => 20, '\n' => 49, ' ' or '\t' => 50, '_' => 51, _ => -1 };
    }

    public static char DecodeChar(int u)
    {
        if (u >= 0 && u <= 17) return (char)(u + 42);
        if (u >= 21 && u <= 48) return (char)(u + 42);
        return u switch { 18 => '!', 19 => '=', 20 => '&', 49 => ' ', 50 => ' ', 51 => '_', _ => '#' };
    }

    /// <summary>Count of encodable characters in text (what ebnaut would use for -N).</summary>
    public static int CountChars(string text)
    {
        int n = 0;
        for (int i = 0; i < text.Length; i++)
            if (!(i == text.Length - 1 && text[i] == '\n') && EncodeChar(text[i]) >= 0) n++;
        return n;
    }

    public byte[] SourceBits(string text)
    {
        var bits = new byte[LB];
        int nt = 0;
        for (int i = 0; i < text.Length; i++)
        {
            if (i == text.Length - 1 && text[i] == '\n') continue;
            int u = EncodeChar(text[i]);
            if (u < 0) continue;
            if (nt / 6 >= Nchars) throw new ArgumentException("message longer than N chars");
            for (int b = 0; b < 6; b++) bits[nt + b] = (byte)((u >> b) & 1);
            nt += 6;
        }
        if (nt / 6 != Nchars) throw new ArgumentException($"message has {nt / 6} chars, expected {Nchars}");
        MakeCrc(bits, nt, bits, nt);
        return bits;
    }

    void MakeCrc(byte[] data, int len, byte[] dest, int destOff)
    {
        if (CrcLen == 0) return;
        ulong c = CrcList[CrcLen];
        var poly = new byte[CrcLen + 1];
        for (int i = 0; i <= CrcLen; i++) poly[i] = (byte)(((c >> (CrcLen - i)) & 1) != 0 ? 1 : 0);
        var buf = new byte[len + CrcLen];
        Array.Copy(data, buf, len);
        for (int i = 0; i < len; i++)
            if (buf[i] != 0) for (int j = 0; j <= CrcLen; j++) buf[i + j] ^= poly[j];
        Array.Copy(buf, len, dest, destOff, CrcLen);
    }

    public bool CheckCrc(byte[] bits)
    {
        if (CrcLen == 0) return true;
        var crc = new byte[CrcLen];
        MakeCrc(bits, LB - CrcLen, crc, 0);
        for (int i = 0; i < CrcLen; i++) if (bits[LB - CrcLen + i] != crc[i]) return false;
        return true;
    }

    public string BitsToText(byte[] bits, out bool valid)
    {
        valid = true;
        var sb = new System.Text.StringBuilder();
        for (int i = 0; i < LB - CrcLen; i += 6)
        {
            int u = 0;
            for (int b = 0; b < 6; b++) if (bits[i + b] != 0) u |= 1 << b;
            char ch = DecodeChar(u);
            if (ch == '#') valid = false;
            sb.Append(ch);
        }
        return sb.ToString();
    }

    // ---------------- Interleave ----------------

    /// <summary>For transmission position 'n', return index into the non-interleaved code bits.</summary>
    public int Interleave(int n)
    {
        int N = Nsymbols;
        int H = N / IW, L = N % IW;
        if (L != 0) H++;
        int x = n % IW, y = n / IW;
        if (L == 0 || x < L) return x * H + y;
        return L * H + (x - L) * (H - 1) + y;
    }

    // ---------------- Convolutional encoder ----------------

    static int Parity(uint v) => System.Numerics.BitOperations.PopCount(v) & 1;

    /// <summary>Output word for a full K-bit register (newest bit at bit K-1). MSB of word = first symbol (QP[0]).</summary>
    int OutWord(uint reg)
    {
        int w = 0;
        for (int i = 0; i < QD; i++) w = (w << 1) | Parity(QP[i] & reg);
        return w;
    }

    /// <summary>Encode text to transmitted BPSK symbols (+1/-1) in transmission order.</summary>
    public double[] EncodeSymbols(string text)
    {
        var src = SourceBits(text);
        var sig = new double[Nsymbols];
        uint state = 0; int nb = 0;
        int total = LB + QK - 1;
        for (int i = 0; i < total; i++)
        {
            uint b = i < LB ? src[i] : 0u;
            uint reg = state | (b << (QK - 1));
            int w = OutWord(reg);
            for (int j = QD - 1; j >= 0; j--) sig[nb++] = ((w >> j) & 1) != 0 ? 1 : -1;
            state = reg >> 1;
        }
        var tx = new double[Nsymbols];
        for (int n = 0; n < Nsymbols; n++) tx[n] = sig[Interleave(n)];
        return tx;
    }

    // ---------------- Soft Viterbi ----------------

    ushort[] _outTable;

    /// <summary>
    /// ML decode. 'soft' is the de-interleaved soft value per code bit (positive => bit 1).
    /// Returns LB decoded source bits and the path metric.
    /// </summary>
    public byte[] Viterbi(double[] soft, out double metric, CancellationToken ct = default)
    {
        int K = QK;
        if (K < 2)
        {
            var hb = new byte[LB];
            metric = 0;
            for (int i = 0; i < LB; i++) { hb[i] = (byte)(soft[i] > 0 ? 1 : 0); metric += Math.Abs(soft[i]); }
            return hb;
        }
        int nstates = 1 << (K - 1);
        int mask = nstates - 1;
        int T = LB + K - 1;

        if (_outTable == null)
        {
            var ot = new ushort[1 << K];
            Parallel.For(0, 1 << K, r => ot[r] = (ushort)OutWord((uint)r));
            _outTable = ot;
        }
        var outT = _outTable;

        var oldM = new float[nstates];
        var newM = new float[nstates];
        Array.Fill(oldM, -1e30f);
        oldM[0] = 0;

        int words = Math.Max(1, nstates / 64);
        var dec = new ulong[T][];
        var bm = new float[1 << QD];

        const int Block = 4096;
        int nblocks = (nstates + Block - 1) / Block;

        for (int t = 0; t < T; t++)
        {
            ct.ThrowIfCancellationRequested();
            // Branch metric table over all output words
            float sumNeg = 0;
            for (int k = 0; k < QD; k++) sumNeg -= (float)soft[t * QD + k];
            bm[0] = sumNeg;
            for (int w = 1; w < bm.Length; w++)
            {
                int low = System.Numerics.BitOperations.TrailingZeroCount(w);
                int k = QD - 1 - low;
                bm[w] = bm[w & (w - 1)] + 2f * (float)soft[t * QD + k];
            }

            var d = new ulong[words];
            var om = oldM; var nm = newM; var bmt = bm;
            Parallel.For(0, nblocks, blk =>
            {
                int s0 = blk * Block, s1 = Math.Min(nstates, s0 + Block);
                for (int ns = s0; ns < s1; ns++)
                {
                    int r0 = ns << 1, r1 = r0 | 1;
                    float m0 = om[r0 & mask] + bmt[outT[r0]];
                    float m1 = om[r1 & mask] + bmt[outT[r1]];
                    if (m1 > m0) { nm[ns] = m1; d[ns >> 6] |= 1UL << (ns & 63); }
                    else nm[ns] = m0;
                }
            });
            // Note: when nstates < 64 all in one block, single thread, so no race on d[0].
            dec[t] = d;
            (oldM, newM) = (newM, oldM);
        }

        metric = oldM[0];
        var bits = new byte[T];
        int st = 0;
        for (int t = T - 1; t >= 0; t--)
        {
            int x = (int)((dec[t][st >> 6] >> (st & 63)) & 1);
            bits[t] = (byte)(st >> (K - 2));
            st = ((st << 1) | x) & mask;
        }
        var outBits = new byte[LB];
        Array.Copy(bits, outBits, LB);
        return outBits;
    }

    /// <summary>
    /// Full decode from complex symbol amplitudes in transmission order.
    /// Rotates to the reference phase (as ebnaut does) and tries both polarities.
    /// </summary>
    public DecodeResult Decode(Complex[] symamps, CancellationToken ct = default)
    {
        if (symamps.Length != Nsymbols) throw new ArgumentException("symbol count mismatch");
        // Missing / not-yet-received symbols are zero = erasures, which the soft Viterbi handles.
        // Only refuse when almost nothing is present: all-zero input would "decode" as the all-zero codeword.
        int nz = symamps.Count(a => a.Magnitude > 0);
        if (nz < Math.Max(8, Nsymbols / 10)) return new DecodeResult { Text = "", CrcOk = false, ValidChars = false, Metric = 0 };
        Complex sumsq = Complex.Zero;
        foreach (var a in symamps) sumsq += a * a;
        Complex reff = Complex.Sqrt(sumsq);
        if (reff.Magnitude > 0) reff /= reff.Magnitude; else reff = Complex.One;

        var rot = new Complex[Nsymbols];
        for (int i = 0; i < Nsymbols; i++) rot[i] = symamps[i] / reff;

        DecodeResult best = null;
        foreach (int sign in new[] { 1, -1 })
        {
            var soft = new double[Nsymbols];
            for (int n = 0; n < Nsymbols; n++) soft[Interleave(n)] = sign * rot[n].Real;
            var bits = Viterbi(soft, out double metric, ct);
            bool crc = CheckCrc(bits);
            string text = BitsToText(bits, out bool validChars);
            var r = new DecodeResult
            {
                Text = text, CrcOk = crc, ValidChars = validChars, Metric = metric,
                RefPhaseDeg = (sign > 0 ? 0 : 180) - reff.Phase * 180 / Math.PI
            };
            if (r.Success) { r.EbN0dB = EstimateEbN0(symamps, text); return r; }
            if (best == null) best = r;
        }
        return best;
    }

    // ---------------- List decoding (as ebnaut -L) ----------------

    /// <summary>
    /// List decode: candidate messages are generated in order of decreasing likelihood (best path, 2nd best, ...)
    /// until one passes the CRC and character checks, or maxList candidates have been tried.
    /// Exact tree-trellis search: forward Viterbi metrics for every state and step are the A* heuristic for a
    /// backward best-first search from the terminating state, so paths come out in true metric order.
    /// Returns null if nothing in the list passes, or if the trellis is too big to hold in memory.
    /// </summary>
    public DecodeResult DecodeList(Complex[] symamps, int maxList, CancellationToken ct = default)
    {
        if (symamps.Length != Nsymbols || QK < 2 || maxList < 2) return null;
        int nz = symamps.Count(a => a.Magnitude > 0);
        if (nz < Math.Max(8, Nsymbols / 10)) return null;
        int nstates = 1 << (QK - 1), T = LB + QK - 1;
        if ((long)nstates * (T + 1) * 4 > 1_500_000_000L) return null;   // K>=23: too much memory for the forward metrics

        Complex sumsq = Complex.Zero;
        foreach (var a in symamps) sumsq += a * a;
        Complex reff = Complex.Sqrt(sumsq);
        if (reff.Magnitude > 0) reff /= reff.Magnitude; else reff = Complex.One;

        foreach (int sign in new[] { 1, -1 })
        {
            var soft = new double[Nsymbols];
            for (int n = 0; n < Nsymbols; n++) soft[Interleave(n)] = sign * (symamps[n] / reff).Real;
            var r = ListSearch(soft, maxList, ct);
            if (r != null)
            {
                r.RefPhaseDeg = (sign > 0 ? 0 : 180) - reff.Phase * 180 / Math.PI;
                r.EbN0dB = EstimateEbN0(symamps, r.Text);
                return r;
            }
        }
        return null;
    }

    DecodeResult ListSearch(double[] soft, int maxList, CancellationToken ct)
    {
        int K = QK, nstates = 1 << (K - 1), mask = nstates - 1, T = LB + K - 1;
        if (_outTable == null)
        {
            var ot = new ushort[1 << K];
            Parallel.For(0, 1 << K, r => ot[r] = (ushort)OutWord((uint)r));
            _outTable = ot;
        }
        var outT = _outTable;

        // branch metric tables per step
        var bm = new float[T][];
        for (int t = 0; t < T; t++)
        {
            var b = new float[1 << QD];
            float sumNeg = 0;
            for (int k = 0; k < QD; k++) sumNeg -= (float)soft[t * QD + k];
            b[0] = sumNeg;
            for (int w = 1; w < b.Length; w++)
            {
                int low = System.Numerics.BitOperations.TrailingZeroCount(w);
                b[w] = b[w & (w - 1)] + 2f * (float)soft[t * QD + (QD - 1 - low)];
            }
            bm[t] = b;
        }

        // forward metrics alpha[t][s]: best metric from the start (state 0) to state s after t steps
        var alpha = new float[T + 1][];
        alpha[0] = new float[nstates]; Array.Fill(alpha[0], float.NegativeInfinity); alpha[0][0] = 0;
        for (int t = 0; t < T; t++)
        {
            ct.ThrowIfCancellationRequested();
            var prev = alpha[t]; var cur = new float[nstates]; var b = bm[t];
            Parallel.For(0, Math.Max(1, nstates / 4096), blk =>
            {
                int s0 = blk * 4096, s1 = Math.Min(nstates, s0 + 4096);
                for (int ns = s0; ns < s1; ns++)
                {
                    int r0 = ns << 1, r1 = r0 | 1;
                    float m0 = prev[r0 & mask] + b[outT[r0]], m1 = prev[r1 & mask] + b[outT[r1]];
                    cur[ns] = m0 > m1 ? m0 : m1;
                }
            });
            alpha[t + 1] = cur;
        }
        if (float.IsNegativeInfinity(alpha[T][0])) return null;

        // backward best-first search from (T, state 0). Node: position t, state, metric accumulated from t to T.
        var nodeT = new List<int>(); var nodeS = new List<int>(); var nodeParent = new List<int>(); var nodeBeta = new List<float>();
        var pq = new PriorityQueue<int, float>();
        nodeT.Add(T); nodeS.Add(0); nodeParent.Add(-1); nodeBeta.Add(0);
        pq.Enqueue(0, -alpha[T][0]);
        int complete = 0, pops = 0;
        var bits = new byte[T];
        while (pq.Count > 0)
        {
            int id = pq.Dequeue();
            if ((++pops & 4095) == 0) ct.ThrowIfCancellationRequested();
            int t = nodeT[id], s = nodeS[id];
            if (t == 0)
            {
                if (s != 0) continue;
                // complete path: walk parents (towards T), collecting the input bit of each step
                int n = id, step = 0;
                while (nodeParent[n] >= 0) { int p = nodeParent[n]; bits[step] = (byte)(nodeS[p] >> (K - 2)); n = p; step++; }
                complete++;
                var src = new byte[LB]; Array.Copy(bits, src, LB);
                if (CheckCrc(src))
                {
                    string text = BitsToText(src, out bool valid);
                    if (valid)
                        return new DecodeResult { Text = text, CrcOk = true, ValidChars = true, Metric = alpha[T][0] - (alpha[T][0] - nodeBeta[id]), ListRank = complete };
                }
                if (complete >= maxList) return null;
                continue;
            }
            // predecessors of state s at step t-1
            var b = bm[t - 1]; var a = alpha[t - 1];
            for (int x = 0; x < 2; x++)
            {
                int reg = (s << 1) | x, ps = reg & mask;
                if (float.IsNegativeInfinity(a[ps])) continue;
                float beta = nodeBeta[id] + b[outT[reg]];
                int nid = nodeT.Count;
                nodeT.Add(t - 1); nodeS.Add(ps); nodeParent.Add(id); nodeBeta.Add(beta);
                pq.Enqueue(nid, -(beta + a[ps]));
            }
            if (nodeT.Count > 40_000_000) return null;   // safety limit on search memory
        }
        return null;
    }

    /// <summary>
    /// Amplitude normalisation (as ebnaut -a): divide each symbol by the mean magnitude of the symbols within
    /// a window of 'window' symbols centred on it. Reduces the influence of impulsive noise and fading.
    /// </summary>
    public static Complex[] Normalise(Complex[] a, int window)
    {
        if (window < 2) return a;
        int h = window / 2, n = a.Length;
        var mag = a.Select(z => z.Magnitude).ToArray();
        var pre = new double[n + 1];
        for (int i = 0; i < n; i++) pre[i + 1] = pre[i] + mag[i];
        var o = new Complex[n];
        for (int i = 0; i < n; i++)
        {
            int j0 = Math.Max(0, i - h), j1 = Math.Min(n - 1, i + h);
            int cnt = 0; for (int j = j0; j <= j1; j++) if (mag[j] > 0) cnt++;
            double m = cnt > 0 ? (pre[j1 + 1] - pre[j0]) / cnt : 0;
            o[i] = m > 0 ? a[i] / m : Complex.Zero;
        }
        return o;
    }

    /// <summary>One block of the decode-quality analysis.</summary>
    public sealed record QualityBlock(double StartSec, double Level, double PhaseDeg, double SnrSymbolDb, double Snr1HzDb, int Symbols);

    /// <summary>
    /// Decode quality over time: modulation removed with the decoded text, then per block of ~blockSec:
    /// carrier level (in-phase median), phase, and S/N (noise from the quadrature component).
    /// StartSec is relative to the message start. Missing (zero) symbols are skipped.
    /// </summary>
    public List<QualityBlock> Quality(Complex[] symamps, string text, double symPeriod, double blockSec = 60)
    {
        var res = new List<QualityBlock>();
        double[] c;
        try { c = EncodeSymbols(text); } catch { return res; }
        Complex A = Complex.Zero;
        for (int i = 0; i < Nsymbols; i++) A += c[i] * symamps[i];
        if (A.Magnitude <= 0) return res;
        var rot = Complex.Conjugate(A) / A.Magnitude;     // global carrier phase reference
        int per = Math.Max(4, (int)Math.Round(blockSec / symPeriod));
        for (int b0 = 0; b0 < Nsymbols; b0 += per)
        {
            var z = new List<Complex>();
            for (int i = b0; i < Math.Min(Nsymbols, b0 + per); i++)
                if (symamps[i].Magnitude > 0) z.Add(c[i] * symamps[i] * rot);
            if (z.Count < 4) { res.Add(new QualityBlock(b0 * symPeriod, double.NaN, double.NaN, double.NaN, double.NaN, 0)); continue; }
            Complex m = Complex.Zero; foreach (var v in z) m += v; m /= z.Count;
            var I = z.Select(v => v.Real).ToArray();
            var Q = z.Select(v => v.Imaginary).ToArray();
            double sig = Median(I), mq = Median(Q);
            double sq = 1.4826 * Median(Q.Select(q => Math.Abs(q - mq)).ToArray());
            double noise = 2 * sq * sq;
            double snr = noise > 0 ? 10 * Math.Log10(sig * sig / noise) : 99;
            res.Add(new QualityBlock(b0 * symPeriod, sig, m.Phase * 180 / Math.PI, snr, snr - 10 * Math.Log10(symPeriod), z.Count));
        }
        return res;
    }

    static double Median(double[] v)
    {
        if (v.Length == 0) return 0;
        var s = (double[])v.Clone(); Array.Sort(s);
        return s.Length % 2 == 1 ? s[s.Length / 2] : 0.5 * (s[s.Length / 2 - 1] + s[s.Length / 2]);
    }

    /// <summary>Estimate Eb/N0 by re-encoding the decoded message and measuring the coherent carrier.</summary>
    public double EstimateEbN0(Complex[] symamps, string text)
    {
        double[] c;
        try { c = EncodeSymbols(text); } catch { return double.NaN; }
        // Remove the modulation, skip missing/padded (zero) symbols, rotate to the carrier phase.
        var d = new List<Complex>();
        Complex A = Complex.Zero;
        for (int i = 0; i < Nsymbols; i++)
            if (symamps[i].Magnitude > 0) { var z = c[i] * symamps[i]; d.Add(z); A += z; }
        if (d.Count < 8 || A.Magnitude <= 0) return double.NaN;
        var rot = Complex.Conjugate(A) / A.Magnitude;
        var I = d.Select(z => (z * rot).Real).ToArray();
        var Q = d.Select(z => (z * rot).Imaginary).ToArray();
        // Signal: median in-phase amplitude. Noise: from the quadrature component only (level changes and
        // fading don't appear there), using a median-based estimate so short bursts of interference don't dominate.
        double sig = Median(I);
        double medQ = Median(Q);
        double sigmaQ = 1.4826 * Median(Q.Select(q => Math.Abs(q - medQ)).ToArray());
        double noise = 2 * sigmaQ * sigmaQ;                 // complex noise variance per symbol
        if (noise <= 0) return double.PositiveInfinity;
        // Es/N0 = |A|^2 / complex noise variance (matches ebnaut's convention)
        double esn0 = sig * sig / noise;
        double info = (LB - CrcLen) * 5.7 / 6.0;
        double ebn0 = esn0 * Nsymbols / Math.Max(1, info);
        return 10 * Math.Log10(ebn0);
    }
}

public sealed class DecodeResult
{
    public string Text;
    public bool CrcOk;
    public bool ValidChars;
    public double Metric;
    public double RefPhaseDeg;
    public double EbN0dB = double.NaN;
    public double FreqOffsetHz;
    public int ListRank = 1;          // 1 = best path; >1 = found by list decoding at this rank
    public bool Success => CrcOk && ValidChars;
}
