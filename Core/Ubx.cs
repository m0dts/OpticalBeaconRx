namespace OpticalBeaconRx.Core;

/// <summary>u-blox UBX helpers for timepulse configuration: UBX-CFG-TP5 on u-blox 6/7/8/M8, configuration
/// items (UBX-CFG-VALSET/VALGET, CFG-TP-*) on the M10, which no longer has CFG-TP5.</summary>
public static class Ubx
{
    public static byte[] Frame(byte cls, byte id, byte[] payload)
    {
        var f = new byte[8 + payload.Length];
        f[0] = 0xB5; f[1] = 0x62; f[2] = cls; f[3] = id;
        f[4] = (byte)payload.Length; f[5] = (byte)(payload.Length >> 8);
        Array.Copy(payload, 0, f, 6, payload.Length);
        byte a = 0, b = 0;
        for (int i = 2; i < 6 + payload.Length; i++) { a += f[i]; b += a; }
        f[^2] = a; f[^1] = b;
        return f;
    }

    public static bool CheckFrame(byte[] f)
    {
        if (f.Length < 8) return false;
        byte a = 0, b = 0;
        for (int i = 2; i < f.Length - 2; i++) { a += f[i]; b += a; }
        return a == f[^2] && b == f[^1];
    }

    public static string Name(byte cls, byte id) => (cls, id) switch
    {
        (0x06, 0x31) => "CFG-TP5",
        (0x06, 0x07) => "CFG-TP",
        (0x06, 0x09) => "CFG-CFG",
        (0x06, 0x8A) => "CFG-VALSET",
        (0x06, 0x8B) => "CFG-VALGET",
        (0x0A, 0x04) => "MON-VER",
        _ => $"0x{cls:X2}/0x{id:X2}"
    };

    public sealed class TimepulseConfig
    {
        public int AntCableDelayNs;
        public int RfGroupDelayNs;
        public uint PeriodUs = 1_000_000;          // when not locked
        public uint PeriodLockedUs = 1_000_000;    // when locked to GPS
        public uint PulseLenUs = 0;                // when not locked (0 = no pulse without fix)
        public uint PulseLenLockedUs = 100_000;
        public int UserDelayNs;
        public uint Flags = 0x77;

        public bool Active { get => (Flags & 1) != 0; set => Set(0, value); }
        public bool LockGps { get => (Flags & 2) != 0; set => Set(1, value); }
        public bool LockedOtherSet { get => (Flags & 4) != 0; set => Set(2, value); }
        public bool IsFreq { get => (Flags & 8) != 0; set => Set(3, value); }
        public bool IsLength { get => (Flags & 16) != 0; set => Set(4, value); }
        public bool AlignToTow { get => (Flags & 32) != 0; set => Set(5, value); }
        public bool RisingEdge { get => (Flags & 64) != 0; set => Set(6, value); }
        public bool GpsTimeGrid { get => (Flags & 128) != 0; set => Set(7, value); }
        void Set(int bit, bool v) { if (v) Flags |= 1u << bit; else Flags &= ~(1u << bit); }

        public override string ToString()
        {
            string unit = IsFreq ? "Hz" : "us";
            string len = IsLength ? "us" : "(ratio)";
            return $"{(Active ? "active" : "OFF")}, locked {PeriodLockedUs} {unit} len {PulseLenLockedUs} {len}, " +
                   $"no-fix {PeriodUs} {unit} len {PulseLenUs} {len}, {(RisingEdge ? "rising" : "falling")} edge, " +
                   $"{(AlignToTow ? "aligned" : "not aligned")} to {(GpsTimeGrid ? "GPS" : "UTC")} second, cable delay {AntCableDelayNs} ns, flags 0x{Flags:X2}";
        }

        /// <summary>Standard 1PPS: 1 Hz, rising edge on the UTC second.</summary>
        public static TimepulseConfig OnePps(uint pulseMs, bool pulseWithoutFix, bool rising, int cableDelayNs) => new()
        {
            PeriodUs = 1_000_000, PeriodLockedUs = 1_000_000,
            PulseLenLockedUs = pulseMs * 1000, PulseLenUs = pulseWithoutFix ? pulseMs * 1000 : 0,
            AntCableDelayNs = cableDelayNs,
            Flags = 0x37 | (rising ? 0x40u : 0)    // active, lockGps, lockedOtherSet, isLength, alignToTow, UTC grid
        };
    }

    public static byte[] BuildTp5(TimepulseConfig c, byte tpIdx = 0)
    {
        var p = new byte[32];
        p[0] = tpIdx;
        void I2(int o, int v) { p[o] = (byte)v; p[o + 1] = (byte)(v >> 8); }
        void U4(int o, uint v) { p[o] = (byte)v; p[o + 1] = (byte)(v >> 8); p[o + 2] = (byte)(v >> 16); p[o + 3] = (byte)(v >> 24); }
        I2(4, c.AntCableDelayNs); I2(6, c.RfGroupDelayNs);
        U4(8, c.PeriodUs); U4(12, c.PeriodLockedUs);
        U4(16, c.PulseLenUs); U4(20, c.PulseLenLockedUs);
        U4(24, (uint)c.UserDelayNs); U4(28, c.Flags);
        return p;
    }

    public static TimepulseConfig ParseTp5(byte[] p)
    {
        uint U4(int o) => (uint)(p[o] | (p[o + 1] << 8) | (p[o + 2] << 16) | (p[o + 3] << 24));
        short I2(int o) => (short)(p[o] | (p[o + 1] << 8));
        return new TimepulseConfig
        {
            AntCableDelayNs = I2(4), RfGroupDelayNs = I2(6),
            PeriodUs = U4(8), PeriodLockedUs = U4(12),
            PulseLenUs = U4(16), PulseLenLockedUs = U4(20),
            UserDelayNs = (int)U4(24), Flags = U4(28)
        };
    }

    /// <summary>Poll CFG-TP5 for timepulse 0.</summary>
    public static byte[] PollTp5Payload() => new byte[] { 0 };

    // ---------- M10 (u-blox M10 SPG 5.10 interface description, UBX-21035062, sections 3.10.4/5 and 4.9.25) ----------
    const uint KeyPulseDef = 0x20050023, KeyLengthDef = 0x20050030, KeyCableDelay = 0x30050001,
               KeyPeriod = 0x40050002, KeyPeriodLocked = 0x40050003, KeyLen = 0x40050004, KeyLenLocked = 0x40050005,
               KeyUserDelay = 0x40050006, KeyEnable = 0x10050007, KeySyncGnss = 0x10050008, KeyUseLocked = 0x10050009,
               KeyAlignTow = 0x1005000A, KeyPolarity = 0x1005000B, KeyTimeGrid = 0x2005000C;

    /// <summary>True if a MON-VER reply (hardware version, extension strings) is from an M10: HW 000A0000 or protocol 34 and up.</summary>
    public static bool IsM10(string hw, IEnumerable<string> extensions)
    {
        if (hw.StartsWith("000A", StringComparison.OrdinalIgnoreCase)) return true;
        foreach (var e in extensions)
            if (e.StartsWith("PROTVER=") && int.TryParse(e[8..].Split('.')[0], out int v) && v >= 34) return true;
        return false;
    }

    // value size in bytes, from bits 28-30 of the key
    static int ValueSize(uint key) => ((key >> 28) & 7) switch { 1 or 2 => 1, 3 => 2, 4 => 4, 5 => 8, _ => 0 };

    /// <summary>CFG-VALSET payload setting the timepulse in the RAM layer (effective at once, lost at power-off until saved).</summary>
    public static byte[] BuildTpValset(TimepulseConfig c)
    {
        var p = new List<byte> { 0, 1 /* RAM */, 0, 0 };
        void Put(uint key, uint v)
        {
            for (int i = 0; i < 4; i++) p.Add((byte)(key >> (8 * i)));
            for (int i = 0; i < ValueSize(key); i++) p.Add((byte)(v >> (8 * i)));
        }
        Put(KeyPulseDef, 0);                 // period, not frequency
        Put(KeyLengthDef, 1);                // length in us, not ratio
        Put(KeyCableDelay, (uint)c.AntCableDelayNs);
        Put(KeyPeriod, c.PeriodUs); Put(KeyPeriodLocked, c.PeriodLockedUs);
        Put(KeyLen, c.PulseLenUs); Put(KeyLenLocked, c.PulseLenLockedUs);
        Put(KeyUserDelay, (uint)c.UserDelayNs);
        Put(KeyEnable, c.Active ? 1u : 0); Put(KeySyncGnss, c.LockGps ? 1u : 0); Put(KeyUseLocked, c.LockedOtherSet ? 1u : 0);
        Put(KeyAlignTow, c.AlignToTow ? 1u : 0); Put(KeyPolarity, c.RisingEdge ? 1u : 0);
        Put(KeyTimeGrid, c.GpsTimeGrid ? 1u : 0);
        return p.ToArray();
    }

    /// <summary>CFG-VALGET payload asking for the timepulse items above from the RAM layer.</summary>
    public static byte[] PollTpValgetPayload()
    {
        var p = new List<byte> { 0, 0 /* RAM */, 0, 0 };
        foreach (uint key in new[] { KeyPulseDef, KeyLengthDef, KeyCableDelay, KeyPeriod, KeyPeriodLocked, KeyLen, KeyLenLocked,
                                     KeyUserDelay, KeyEnable, KeySyncGnss, KeyUseLocked, KeyAlignTow, KeyPolarity, KeyTimeGrid })
            for (int i = 0; i < 4; i++) p.Add((byte)(key >> (8 * i)));
        return p.ToArray();
    }

    /// <summary>Timepulse settings from a CFG-VALGET reply, or null if it doesn't hold the pulse length.</summary>
    public static TimepulseConfig ParseTpValget(byte[] p)
    {
        if (p.Length < 4 || p[0] != 1) return null;
        var c = new TimepulseConfig { Flags = 0 };
        bool got = false;
        for (int o = 4; o + 4 <= p.Length;)
        {
            uint key = (uint)(p[o] | (p[o + 1] << 8) | (p[o + 2] << 16) | (p[o + 3] << 24));
            o += 4;
            int size = ValueSize(key);
            if (size == 0 || o + size > p.Length) break;
            uint v = 0;
            for (int i = 0; i < Math.Min(size, 4); i++) v |= (uint)p[o + i] << (8 * i);
            o += size;
            switch (key)
            {
                case KeyPulseDef: c.IsFreq = v == 1; break;
                case KeyLengthDef: c.IsLength = v == 1; break;
                case KeyCableDelay: c.AntCableDelayNs = (short)v; break;
                case KeyPeriod: c.PeriodUs = v; break;
                case KeyPeriodLocked: c.PeriodLockedUs = v; break;
                case KeyLen: c.PulseLenUs = v; break;
                case KeyLenLocked: c.PulseLenLockedUs = v; got = true; break;
                case KeyUserDelay: c.UserDelayNs = (int)v; break;
                case KeyEnable: c.Active = v != 0; break;
                case KeySyncGnss: c.LockGps = v != 0; break;
                case KeyUseLocked: c.LockedOtherSet = v != 0; break;
                case KeyAlignTow: c.AlignToTow = v != 0; break;
                case KeyPolarity: c.RisingEdge = v != 0; break;
                case KeyTimeGrid: c.GpsTimeGrid = v != 0; break;
            }
        }
        return got ? c : null;
    }

    /// <summary>CFG-CFG for the M10: save to battery-backed RAM, and flash if fitted (the default with no device mask).</summary>
    public static byte[] SaveConfigPayloadM10() => new byte[] { 0, 0, 0, 0, 0xFF, 0xFF, 0, 0, 0, 0, 0, 0 };

    /// <summary>CFG-CFG: save current configuration to BBR/flash/EEPROM.</summary>
    public static byte[] SaveConfigPayload() => new byte[]
    {
        0, 0, 0, 0,             // clearMask
        0xFF, 0xFF, 0, 0,       // saveMask: all sections
        0, 0, 0, 0,             // loadMask
        0x17                    // devBBR | devFlash | devEEPROM | devSpiFlash
    };
}
