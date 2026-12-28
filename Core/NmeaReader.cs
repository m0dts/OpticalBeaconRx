using System.Diagnostics;
using System.Globalization;
using System.IO.Ports;
using System.Text;

namespace OpticalBeaconRx.Core;

/// <summary>Reads NMEA RMC/ZDA sentences and records UTC time + local arrival time.</summary>
public sealed class NmeaReader : IDisposable
{
    SerialPort _port;
    readonly StringBuilder _line = new();
    readonly object _lock = new();

    public double LastUtc { get; private set; } = double.NaN;      // unix seconds
    public double LastArrival { get; private set; } = double.NaN;  // Stopwatch seconds
    public string LastSentence { get; private set; } = "";
    public int SentenceCount { get; private set; }

    public event Action<string> Error;

    public static double Now => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;

    public void Open(string portName, int baud)
    {
        Close();
        ResetStatus();
        _port = new SerialPort(portName, baud) { NewLine = "\n", ReadTimeout = 500 };
        _port.DataReceived += OnData;
        _port.Open();
    }

    public void Close()
    {
        if (_port == null) return;
        try { _port.DataReceived -= OnData; _port.Close(); } catch { }
        _port.Dispose(); _port = null;
    }

    public void Dispose() => Close();

    public bool TryGetLatest(out double utc, out double arrival)
    {
        lock (_lock) { utc = LastUtc; arrival = LastArrival; }
        return !double.IsNaN(utc);
    }

    public bool IsOpen => _port?.IsOpen == true;
    public string PortName => _port?.PortName;

    void OnData(object sender, SerialDataReceivedEventArgs e)
    {
        double arrival = Now;
        byte[] buf;
        try
        {
            int n = _port.BytesToRead;
            buf = new byte[n];
            n = _port.Read(buf, 0, n);
            if (n < buf.Length) Array.Resize(ref buf, n);
        }
        catch (Exception ex) { Error?.Invoke(ex.Message); return; }
        try { FeedBytes(buf, arrival); }
        catch (Exception ex) { Error?.Invoke("NMEA parse error: " + ex.Message); }   // never let the serial thread die
    }

    // ---------- byte stream: NMEA text interleaved with binary UBX frames ----------
    readonly List<byte> _ubx = new();
    int _ubxNeed = -1;      // -1 = not in a UBX frame

    /// <summary>Feed raw serial bytes (exposed for testing).</summary>
    public void FeedBytes(byte[] data, double arrival)
    {
        foreach (byte b in data)
        {
            BytesReceived++;
            if (b >= 0x80) BinaryBytes++;
            if (_ubx.Count > 0)
            {
                _ubx.Add(b);
                if (_ubx.Count == 2 && b != 0x62) { _ubx.Clear(); _ubxNeed = -1; continue; }
                if (_ubx.Count == 6) _ubxNeed = 8 + (_ubx[4] | (_ubx[5] << 8));
                if (_ubxNeed > 0 && _ubx.Count >= _ubxNeed)
                {
                    HandleUbx(_ubx.ToArray());
                    _ubx.Clear(); _ubxNeed = -1;
                }
                else if (_ubx.Count > 1100) { _ubx.Clear(); _ubxNeed = -1; }
                continue;
            }
            if (b == 0xB5) { _ubx.Clear(); _ubx.Add(b); _ubxNeed = -1; continue; }

            char c = (char)b;
            if (c == '\n')
            {
                string s = _line.ToString().Trim();
                _line.Clear();
                if (s.Length > 6) Parse(s, arrival);
            }
            else if (c != '\r') { _line.Append(c); if (_line.Length > 200) _line.Clear(); }
        }
    }

    public event Action<string> UbxMessage;          // human-readable ACK/NAK/config reports
    public Ubx.TimepulseConfig LastTp5 { get; private set; }
    public void ClearTp5() => LastTp5 = null;
    /// <summary>u-blox M10, from its MON-VER reply: configured with CFG-VALSET instead of CFG-TP5.</summary>
    public bool IsUbloxM10 { get; private set; }
    /// <summary>Board name ("" if unknown). u-blox's own modules report MOD=...; boards built on the bare M10 chip,
    /// such as the Quescan G10A-F30, don't, so those can only be named as a type.</summary>
    public string Board { get; private set; } = "";
    readonly Dictionary<int, bool> _acks = new();   // (class << 8 | id) -> accepted
    /// <summary>Whether the module accepted (true) or rejected (false) this message since it was last sent; null = no answer.</summary>
    public bool? AckFor(byte cls, byte id) { lock (_lock) return _acks.TryGetValue(cls << 8 | id, out bool ok) ? ok : null; }

    public long BytesReceived { get; private set; }
    public long BinaryBytes { get; private set; }
    public int UbxFrames { get; private set; }
    public double LastUbxArrival { get; private set; } = double.NaN;
    public bool LogUbxHex { get; set; } = true;

    void HandleUbx(byte[] f)
    {
        if (!Ubx.CheckFrame(f)) { UbxMessage?.Invoke("UBX frame checksum error: " + Hex(f)); return; }
        UbxFrames++;
        LastUbxArrival = Now;
        byte cls = f[2], id = f[3];
        int len = f[4] | (f[5] << 8);
        if (LogUbxHex) UbxMessage?.Invoke($"GPS -> UBX {Ubx.Name(cls, id)} len {len}: {Hex(f)}");
        var payload = new byte[len];
        Array.Copy(f, 6, payload, 0, len);
        if (cls == 0x05)
        {
            string what = len >= 2 ? Ubx.Name(payload[0], payload[1]) : "?";
            if (len >= 2) lock (_lock) _acks[payload[0] << 8 | payload[1]] = id == 1;
            UbxMessage?.Invoke(id == 1 ? $"GPS ACK {what}" : $"GPS NAK {what} (rejected)");
        }
        else if (cls == 0x06 && id == 0x31 && len >= 32)
        {
            LastTp5 = Ubx.ParseTp5(payload);
            UbxMessage?.Invoke("GPS timepulse: " + LastTp5);
        }
        else if (cls == 0x06 && id == 0x8B)
        {
            if (Ubx.ParseTpValget(payload) is { } tp)
            {
                LastTp5 = tp;
                UbxMessage?.Invoke("GPS timepulse: " + tp);
            }
        }
        else if (cls == 0x06 && id == 0x07 && len >= 20)
        {
            uint U4(int o) => (uint)(payload[o] | (payload[o + 1] << 8) | (payload[o + 2] << 16) | (payload[o + 3] << 24));
            int status = (sbyte)payload[8];
            UbxMessage?.Invoke($"GPS timepulse (CFG-TP): interval {U4(0)} us, length {U4(4)} us, " +
                $"{(status > 0 ? "rising" : status < 0 ? "falling" : "DISABLED")}, time ref {(payload[9] == 0 ? "UTC" : payload[9] == 1 ? "GPS" : "local")}, " +
                $"cable delay {(short)(payload[12] | payload[13] << 8)} ns");
        }
        else if (cls == 0x0A && id == 0x04)
        {
            // MON-VER: swVersion[30], hwVersion[10], then extensions[30]...
            string Str(int o, int l) => o + l <= payload.Length ? Encoding.ASCII.GetString(payload, o, l).Split('\0')[0].Trim() : "";
            var ext = new List<string>();
            for (int o = 40; o + 30 <= payload.Length; o += 30) { var e = Str(o, 30); if (e != "") ext.Add(e); }
            IsUbloxM10 = Ubx.IsM10(Str(30, 10), ext);
            string mod = ext.Find(e => e.StartsWith("MOD="));
            Board = mod != null ? mod[4..] : IsUbloxM10 ? "G10A-F30 or similar" : "";
            Identity = $"u-blox{(IsUbloxM10 ? " M10" : "")}: SW {Str(0, 30)}, HW {Str(30, 10)}{(ext.Count > 0 ? ", " + string.Join(", ", ext) : "")}";
            UbxMessage?.Invoke("GPS identity: " + Identity);
        }
    }

    public void SendUbx(byte cls, byte id, byte[] payload)
    {
        if (!IsOpen) throw new InvalidOperationException("GPS serial port not open");
        var f = Ubx.Frame(cls, id, payload);
        lock (_lock) _acks.Remove(cls << 8 | id);
        _port.Write(f, 0, f.Length);
        if (LogUbxHex) UbxMessage?.Invoke($"GPS <- UBX {Ubx.Name(cls, id)}: {Hex(f)}");
    }

    /// <summary>Send an NMEA-style command; body without '$' and checksum, e.g. "PMTK285,4,10".</summary>
    public void SendNmea(string body)
    {
        if (!IsOpen) throw new InvalidOperationException("GPS serial port not open");
        string line = Mtk.WithChecksum(body);
        _port.Write(line + "\r\n");
        UbxMessage?.Invoke("GPS <- " + line);
    }

    /// <summary>Best guess at the GPS chipset from its NMEA style.</summary>
    /// <summary>Module identity confirmed by a reply to an identification query ("" until known).</summary>
    public string Identity { get; private set; } = "";
    /// <summary>Best guess from the NMEA output style (no query needed).</summary>
    public string NmeaStyle { get; private set; } = "";
    public string ChipType => Identity != "" ? Identity : NmeaStyle;
    public void ClearIdentity() { Identity = ""; Board = ""; IsUbloxM10 = false; }

    bool _sawVtg;

    void DetectChip(string type, string[] f)
    {
        if (type == "VTG") _sawVtg = true;
        if (type == "GGA" && f.Length > 14)
        {
            bool threeDecTime = f[1].Length == 10;           // hhmmss.sss
            bool stationId = f[14] == "0000";
            if (threeDecTime && stationId) NmeaStyle = _sawVtg ? "MTK-style NMEA (unconfirmed)" : "SiRF-style NMEA, no VTG (unconfirmed)";
            else if (f[1].Length == 9 && f[2].Length == 10) NmeaStyle = "u-blox-style NMEA (unconfirmed)";
        }
    }

    static string Hex(byte[] f) => f.Length > 48 ? BitConverter.ToString(f, 0, 48) + "..." : BitConverter.ToString(f);

    // Exposed for testing
    public void Parse(string s, double arrival)
    {
        if (s[0] != '$') return;
        int star = s.IndexOf('*');
        if (star > 0 && star + 2 < s.Length)
        {
            int sum = 0;
            for (int i = 1; i < star; i++) sum ^= s[i];
            if (!int.TryParse(s.AsSpan(star + 1, 2), NumberStyles.HexNumber, null, out int given) || given != sum) return;
            s = s[..star];
        }
        var f = s.Split(',');
        if (f[0].StartsWith("$PMTK"))
        {
            UbxMessage?.Invoke("GPS -> " + s + "  " + Mtk.Describe(f));
            if (f[0] == "$PMTK705" && f.Length > 1) Identity = "MediaTek: " + string.Join(" ", f.Skip(1));
            else if (!Identity.StartsWith("MediaTek")) Identity = "MediaTek";
            return;
        }
        if (f[0].StartsWith("$PSRF"))
        {
            // SiRF proprietary reply, e.g. $PSRF195 (software version) to $PSRF125
            UbxMessage?.Invoke("GPS -> " + s);
            string body = string.Join(",", f.Skip(1)).Trim(',');
            // e.g. "GSD4e_4.1.2-P1 R+ 11/15/2011 ..." -> "SiRFstarIV GSD4e 4.1.2-P1"
            string fw = body.Split(' ')[0];
            string chip = fw.StartsWith("GSD4") ? "SiRFstarIV " + fw.Replace('_', ' ') : "SiRF " + fw.Replace('_', ' ');
            Identity = f[0] == "$PSRF195" ? chip : (Identity.StartsWith("SiRF") ? Identity : "SiRF");
            return;
        }
        if (f[0].Length >= 6 && f[0][3..] == "TXT")
        {
            // $xxTXT,nn,mm,tt,text : CASIC (AT6558) and u-blox send identity text here
            string text = f.Length > 4 ? string.Join(",", f.Skip(4)).Trim() : "";   // text may itself contain commas
            UbxMessage?.Invoke("GPS TXT: " + text);
            if (System.Text.RegularExpressions.Regex.IsMatch(text, "CASIC|URANUS|AT65|ATGM|\\bMA=|\\bSW=|\\bHW=|\\bIC=|\\bPN=", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            {
                string prev = Identity.StartsWith("CASIC") ? Identity : "CASIC (AT6558-type):";
                Identity = prev.Contains(text) ? prev : prev + " " + text;
            }
            else if (text.Contains("u-blox", StringComparison.OrdinalIgnoreCase) && Identity == "") Identity = "u-blox: " + text;
            return;
        }
        string type = f[0].Length >= 6 ? f[0][3..] : "";
        LastAnyArrival = arrival;
        DetectChip(type, f);
        ParseStatus(type, f, arrival);
        try { ParseSatellites(type, f); } catch { }
        double? utc = null;
        try
        {
            if (type == "RMC" && f.Length > 9 && f[2] == "A")
                utc = ToUnix(f[1], int.Parse(f[9][..2]), int.Parse(f[9][2..4]), 2000 + int.Parse(f[9][4..6]));
            else if (type == "ZDA" && f.Length > 4 && f[1].Length >= 6 && f[4].Length == 4)
                utc = ToUnix(f[1], int.Parse(f[2]), int.Parse(f[3]), int.Parse(f[4]));
        }
        catch { return; }
        if (utc == null) return;
        lock (_lock)
        {
            LastUtc = utc.Value; LastArrival = arrival; LastSentence = s; SentenceCount++;
        }
    }

    // ---------- GPS status ----------
    public double LastAnyArrival { get; private set; } = double.NaN;
    public string RmcStatus { get; private set; } = "";       // A = valid, V = void
    public int FixQuality { get; private set; } = -1;          // GGA: 0 none, 1 GPS, 2 DGPS...
    public int SatsUsed { get; private set; } = -1;
    public int SatsInView { get; private set; } = -1;
    public string FixMode { get; private set; } = "";          // GSA: 1 none, 2 2D, 3 3D
    public double Hdop { get; private set; } = double.NaN;
    public double Lat { get; private set; } = double.NaN;
    public double Lon { get; private set; } = double.NaN;
    public double AltM { get; private set; } = double.NaN;
    // per satellite system, for the GPS module tab
    static readonly string[] SystemNames = { "GPS", "GLONASS", "Galileo", "BeiDou", "QZSS", "NavIC" };
    readonly int[] _sysUsed = new int[6];
    // satellites listed in GSV: id -> dB-Hz (0 = visible but not received)
    readonly Dictionary<int, int>[] _sysSats = { new(), new(), new(), new(), new(), new() };
    readonly bool[] _gsvStale = new bool[6];     // a new report has begun: the next GSV of this system replaces the list
    // A report takes several sentences (a good part of a second at 9600 baud): it is collected here and only shown
    // once complete, otherwise the display catches half a list ("Using 11, Visible 4").
    readonly int[] _newUsed = new int[6];
    readonly Dictionary<int, int>[] _newSats = { new(), new(), new(), new(), new(), new() };
    readonly bool[] _newGsv = new bool[6];
    string _lastType = "";

    static int SystemOf(string talker) => talker switch { "GP" => 0, "GL" => 1, "GA" => 2, "GB" or "BD" => 3, "GQ" or "QZ" => 4, "GI" => 5, _ => -1 };

    void ParseSatellites(string type, string[] f)
    {
        lock (_lock)
        {
            if (type != _lastType) PublishSatellites();           // a run of GSA or GSV sentences has ended
            if (type == "GSA" && f.Length >= 15)
            {
                if (_lastType != "GSA") Array.Clear(_newUsed);    // first GSA of a new report
                // NMEA 4.10+ ends with the system ID (1 GPS, 2 GLONASS, 3 Galileo, 4 BeiDou, 5 QZSS, 6 NavIC)
                int sys = f.Length > 18 && int.TryParse(f[18], NumberStyles.HexNumber, null, out int id) && id is >= 1 and <= 6 ? id - 1 : SystemOf(f[0][1..3]);
                for (int i = 3; i <= 14; i++)
                {
                    if (!int.TryParse(f[i], out int sv)) continue;
                    int s = sys >= 0 ? sys : sv is >= 65 and <= 96 ? 1 : 0;   // older GN sentences: GLONASS is 65-96
                    _newUsed[s]++;
                }
            }
            else if (type is "RMC" or "GGA") Array.Fill(_gsvStale, true);
            else if (type == "GSV" && f.Length > 3 && SystemOf(f[0][1..3]) is >= 0 and var s)
            {
                // One report can hold several GSV sets per system: one per signal, and on the u-blox M10 another
                // for visible satellites that aren't received. Merge them by satellite number.
                if (_gsvStale[s]) { _newSats[s].Clear(); _gsvStale[s] = false; }
                _newGsv[s] = true;
                for (int i = 4; i + 3 < f.Length; i += 4)
                {
                    if (!int.TryParse(f[i], out int sv)) continue;
                    int.TryParse(f[i + 3], out int cn0);
                    _newSats[s][sv] = Math.Max(cn0, _newSats[s].GetValueOrDefault(sv));
                }
            }
            _lastType = type;
        }
    }

    void PublishSatellites()
    {
        if (_lastType == "GSA") _newUsed.CopyTo(_sysUsed, 0);
        else if (_lastType == "GSV")
        {
            for (int s = 0; s < 6; s++)
            {
                if (!_newGsv[s]) continue;
                _newGsv[s] = false;
                _sysSats[s].Clear();
                foreach (var kv in _newSats[s]) _sysSats[s][kv.Key] = kv.Value;
            }
            SatsInView = _sysSats.Sum(d => d.Count);
        }
    }

    void ResetStatus()
    {
        lock (_lock)
        {
            LastAnyArrival = double.NaN; RmcStatus = ""; FixMode = ""; FixQuality = SatsUsed = SatsInView = -1;
            Hdop = Lat = Lon = AltM = double.NaN;
            Array.Clear(_sysUsed);
            foreach (var d in _sysSats) d.Clear();
            foreach (var d in _newSats) d.Clear();
            Array.Clear(_newGsv); _lastType = "";
        }
    }

    /// <summary>Multi-line fix and satellite table for a fixed-pitch label.</summary>
    public string SatelliteText(double now)
    {
        if (!IsOpen && double.IsNaN(LastAnyArrival)) return "GPS port not open.\nPress Start or Detect module.";
        if (double.IsNaN(LastAnyArrival)) return BytesReceived > 0 ? "No readable NMEA from the port:\ncheck the baud rate." : "No data from the port.";
        double age = now - LastAnyArrival;
        if (age > 5) return $"No NMEA for {age:0} s{(IsOpen ? "" : " (port closed)")}";
        bool fix = FixQuality > 0 || (FixQuality < 0 && RmcStatus == "A");
        var sb = new StringBuilder();
        sb.Append(fix ? $"Fix: {(FixMode is "" or "none" ? "yes" : FixMode)}{(FixQuality == 2 ? " (DGPS/SBAS)" : "")}" : "Fix: NONE");
        if (fix && !double.IsNaN(Hdop)) sb.Append($"   HDOP {Hdop:0.0}");
        sb.Append('\n');
        if (fix && !double.IsNaN(Lat)) sb.Append($"{Lat:0.0000}, {Lon:0.0000}{(double.IsNaN(AltM) ? "" : $"   {AltM:0} m")}\n");
        sb.Append($"{"",-9}{"Using",6}{"Signal",8}{"Visible",9}{"Best",6}{"Mean",6}  dB-Hz\n");
        void Row(string name, int used, int view, List<int> cn0) => sb.Append(
            $"{name,-9}{used,6}{cn0.Count,8}{view,9}{(cn0.Count > 0 ? cn0.Max().ToString() : "-"),6}{(cn0.Count > 0 ? cn0.Average().ToString("0") : "-"),6}\n");
        lock (_lock)
        {
            static List<int> Heard(IEnumerable<int> cn0) => cn0.Where(c => c > 0).ToList();
            Row("Total", _sysUsed.Sum(), _sysSats.Sum(d => d.Count), Heard(_sysSats.SelectMany(d => d.Values)));
            for (int s = 0; s < 6; s++)
                if (_sysUsed[s] > 0 || _sysSats[s].Count > 0) Row(SystemNames[s], _sysUsed[s], _sysSats[s].Count, Heard(_sysSats[s].Values));
        }
        return sb.ToString().TrimEnd();
    }

    void ParseStatus(string type, string[] f, double arrival)
    {
        try
        {
            var ci = CultureInfo.InvariantCulture;
            if (type == "RMC" && f.Length > 2) RmcStatus = f[2];
            else if (type == "GGA" && f.Length > 9)
            {
                if (int.TryParse(f[6], out int q)) FixQuality = q;
                if (int.TryParse(f[7], out int n)) SatsUsed = n;
                if (double.TryParse(f[8], NumberStyles.Float, ci, out double h)) Hdop = h;
                if (double.TryParse(f[9], NumberStyles.Float, ci, out double a)) AltM = a;
                if (f[2].Length >= 4 && f[4].Length >= 5)
                {
                    double la = double.Parse(f[2][..2], ci) + double.Parse(f[2][2..], ci) / 60;
                    double lo = double.Parse(f[4][..3], ci) + double.Parse(f[4][3..], ci) / 60;
                    Lat = f[3] == "S" ? -la : la; Lon = f[5] == "W" ? -lo : lo;
                }
            }
            else if (type == "GSA" && f.Length > 2) FixMode = f[2] switch { "3" => "3D", "2" => "2D", _ => "none" };
        }
        catch { }
    }

    /// <summary>One-line GPS status summary.</summary>
    public string StatusText(double now)
    {
        if (double.IsNaN(LastAnyArrival)) return "GPS: no data";
        double age = now - LastAnyArrival;
        if (age > 5) return $"GPS: no data for {age:0} s";
        string fix = FixQuality switch { -1 => RmcStatus == "A" ? "fix" : RmcStatus == "V" ? "NO FIX" : "?", 0 => "NO FIX", 1 => "GPS fix", 2 => "DGPS fix", 6 => "dead-reckoning", _ => $"fix q{FixQuality}" };
        var sb = new StringBuilder($"GPS: {fix}");
        if (ChipType != "") sb.Insert(0, $"[{ChipType}] ");
        if (FixMode != "") sb.Append($" {FixMode}");
        if (SatsUsed >= 0) sb.Append($"  sats {SatsUsed}");
        if (SatsInView >= 0) sb.Append($"/{SatsInView}");
        if (!double.IsNaN(Hdop)) sb.Append($"  HDOP {Hdop:0.0}");
        if (!double.IsNaN(Lat)) sb.Append($"  {Lat:0.0000},{Lon:0.0000}");
        if (!double.IsNaN(AltM)) sb.Append($"  {AltM:0}m");
        return sb.ToString();
    }

    static double ToUnix(string hhmmss, int day, int month, int year)
    {
        int h = int.Parse(hhmmss[..2]), m = int.Parse(hhmmss[2..4]);
        double sec = double.Parse(hhmmss[4..], CultureInfo.InvariantCulture);
        var dt = new DateTime(year, month, day, h, m, 0, DateTimeKind.Utc);
        return (dt - DateTime.UnixEpoch).TotalSeconds + sec;
    }
}

