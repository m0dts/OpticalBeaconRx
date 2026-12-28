using System.Text.Json;

namespace OpticalBeaconRx.UI;

public sealed class AppSettings
{
    // Defaults = the station setup as saved on 2026-11-20 (M0DTS 2010 Hz EbNaut tests)
    public string AudioDevice { get; set; } = "";       // soundcard name (shown, and the fallback match)
    public string AudioDeviceId { get; set; } = "";     // Windows endpoint ID: identifies the card even when names repeat
    public int SampleRate { get; set; } = 48000;
    public string SerialPort { get; set; } = "COM28";
    public int Baud { get; set; } = 9600;
    public string InputSource { get; set; } = "Soundcard";            // "Soundcard" or "Stream"
    public string StreamAddress { get; set; } = "192.168.1.85:42001";   // vlfrx-tools TCP stream (host:port)
    public bool InvertPps { get; set; }
    public bool SwapChannels { get; set; }
    public int ListenDb { get; set; } = 20;       // playback level relative to the input, dB
    public bool ShowWide { get; set; } = true;
    public int ListSize { get; set; } = 2000;
    public bool Q65Enabled { get; set; }          // decoders are off by default
    public bool EbNautEnabled { get; set; }
    public bool EbAdvancedOpen { get; set; }
    public string Jt9Path { get; set; } = @"C:\WSJT\wsjtx\bin\jt9.exe";
    public string Q65SubMode { get; set; } = "A";
    public int Q65Period { get; set; } = 300;
    public double Q65FreqHz { get; set; } = 2010;
    public double Q65TolHz { get; set; } = 50;
    public int Q65Depth { get; set; } = 3;
    public bool Q65KeepWav { get; set; }
    public int NormSymbols { get; set; } = 10;
    public int SmoothSeconds { get; set; } = 15;
    public int LabelOffset { get; set; }
    public double FMin { get; set; } = 2005;
    public double FMax { get; set; } = 2015;
    public int FftSize { get; set; } = 65536;
    public string Overlap { get; set; } = "75%";
    public bool AutoScale { get; set; } = true;
    public double DbMin { get; set; } = -155;
    public double DbMax { get; set; } = -120;
    public double CarrierHz { get; set; } = 2010;
    public double SymbolPeriod { get; set; } = 2;
    public int Chars { get; set; } = 7;
    public string Code { get; set; } = "8K19A";
    public int CrcLen { get; set; } = 16;
    public DateTime StartUtc { get; set; } = DateTime.UtcNow.Date;
    public double RepeatMin { get; set; } = 0;
    public double SearchHz { get; set; } = 0.2;
    public double SearchStepHz { get; set; } = 0.01;
    public double TimeSearchSec { get; set; } = 0;
    public double TimeStepSec { get; set; } = 0.1;
    public bool Zoom { get; set; } = true;          // (old zoom setting, no longer used)
    public int Decimation { get; set; } = 1;
    public int ZoomLevel { get; set; }
    public bool PpsCentroid { get; set; }
    public int ZoomFft { get; set; } = 2048;
    public string RecordDir { get; set; } = @"e:\My Documents\OpticalBeaconRx";
    public bool RecordWav { get; set; }
    public bool RecordBaseband { get; set; } = true;
    public double RetainHours { get; set; } = 24;
    public int BasebandSlotMin { get; set; } = 15;

    // OBRX_SETTINGS can point at another settings file (portable use, or testing without touching the real one)
    static string FilePath => Environment.GetEnvironmentVariable("OBRX_SETTINGS") is string p && p.Length > 0
        ? p : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "OpticalBeaconRx", "settings.json");

    // Settings from before the rename (EbNautRx) are picked up once and saved under the new name.
    static string OldFilePath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "EbNautRx", "settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (!File.Exists(FilePath) && File.Exists(OldFilePath))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                File.Copy(OldFilePath, FilePath);
            }
        }
        catch { }
        AppSettings s = null;
        try { if (File.Exists(FilePath)) s = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath)); }
        catch { }
        s ??= new AppSettings();
        // On another PC the default (or a copied) recording folder may be on a drive that does not exist
        try
        {
            string root = Path.GetPathRoot(s.RecordDir);
            if (string.IsNullOrWhiteSpace(s.RecordDir) || string.IsNullOrEmpty(root) || !Directory.Exists(root))
                s.RecordDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "OpticalBeaconRx");
        }
        catch { s.RecordDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "OpticalBeaconRx"); }
        return s;
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }
}



