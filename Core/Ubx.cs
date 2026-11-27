namespace OpticalBeaconRx.Core;

/// <summary>u-blox UBX helpers for timepulse configuration (UBX-CFG-TP5, works on u-blox 6/7/8/M8).</summary>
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

    /// <summary>CFG-CFG: save current configuration to BBR/flash/EEPROM.</summary>
    public static byte[] SaveConfigPayload() => new byte[]
    {
        0, 0, 0, 0,             // clearMask
        0xFF, 0xFF, 0, 0,       // saveMask: all sections
        0, 0, 0, 0,             // loadMask
        0x17                    // devBBR | devFlash | devEEPROM | devSpiFlash
    };
}
