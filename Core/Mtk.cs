namespace OpticalBeaconRx.Core;

/// <summary>MediaTek PMTK command helpers (MT3329/MT3339/MT3333 and clones).</summary>
public static class Mtk
{
    public static string WithChecksum(string body)
    {
        int cs = 0;
        foreach (char c in body) cs ^= c;
        return $"${body}*{cs:X2}";
    }

    /// <summary>PMTK285: PPS mode and pulse width.
    /// mode: 0 off, 1 after first fix, 2 3D fix only, 3 2D/3D fix only, 4 always.</summary>
    public static string PpsCommand(int mode, int widthMs) => $"PMTK285,{mode},{widthMs}";

    /// <summary>PMTK255: 1 = align NMEA output to PPS (fixed delay after the pulse).</summary>
    public static string SyncNmeaToPps(bool on) => $"PMTK255,{(on ? 1 : 0)}";

    public const string QueryFirmware = "PMTK605";

    public static readonly string[] PpsModes = { "0 Off", "1 After first fix", "2 3D fix only", "3 2D/3D fix only", "4 Always" };

    public static string Describe(string[] f)
    {
        if (f[0] == "$PMTK001" && f.Length > 2)
        {
            string r = f[2] switch { "0" => "invalid command", "1" => "unsupported command", "2" => "valid but FAILED", "3" => "OK", _ => f[2] };
            return $"(command {f[1]}: {r})";
        }
        if (f[0] == "$PMTK705") return "(firmware release)";
        return "";
    }
}
