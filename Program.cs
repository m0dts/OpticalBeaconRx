namespace OpticalBeaconRx;

static class Program
{
    /// <summary>Where crash reports go (set by the main form to the recording folder).</summary>
    public static string CrashDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "OpticalBeaconRx");

    [STAThread]
    static void Main()
    {
        // Record every unhandled exception, from any thread, with its stack trace.
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) =>
        {
            WriteCrash("UI thread", e.Exception);
            MessageBox.Show($"Error (logged, continuing):\n\n{e.Exception.Message}", "OpticalBeaconRx", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            WriteCrash(e.IsTerminating ? "background thread (FATAL)" : "background thread", e.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, e) => { WriteCrash("unobserved task", e.Exception); e.SetObserved(); };

        ApplicationConfiguration.Initialize();
        var args = Environment.GetCommandLineArgs();
        // Test hook: OpticalBeaconRx --render-quality <startUtc> <code> <nchars> <symSec> <text> <ebbFolder> <loHz> <out.png>
        if (args.Length >= 10 && args[1] == "--render-quality") { RenderQuality(args); return; }
        Application.Run(new UI.MainForm());
    }

    static void RenderQuality(string[] a)
    {
        var start = DateTime.SpecifyKind(DateTime.Parse(a[2]), DateTimeKind.Utc);
        var codec = new Core.EbNautCodec(a[3], int.Parse(a[4]));
        double sym = double.Parse(a[5]);
        double st = (start - DateTime.UnixEpoch).TotalSeconds, dur = codec.Nsymbols * sym;
        var store = Core.BasebandStore.LoadFolder(a[7], st - 2, dur + 4, double.Parse(a[8]), null);
        var amps = store.Symbols(st, sym, codec.Nsymbols, 0, out _);
        var r = codec.Decode(amps);
        var blocks = codec.Quality(amps, a[6], sym, Math.Max(30, Math.Min(120, dur / 20)));
        using var plot = new UI.QualityPlot { Width = 1000, Height = 360 };
        plot.SetData($"\"{a[6]}\"  {start:yyyy-MM-dd HH:mm}Z  Eb/N0 {codec.EstimateEbN0(amps, a[6]):0.0} dB  (decoded '{r.Text}')", start, dur, blocks);
        using var bmp = new Bitmap(plot.Width, plot.Height);
        plot.DrawToBitmap(bmp, new Rectangle(0, 0, plot.Width, plot.Height));
        bmp.Save(a[9]);
    }

    public static void WriteCrash(string where, Exception ex)
    {
        try
        {
            Directory.CreateDirectory(CrashDir);
            string text = $"{DateTime.UtcNow:yyyy-MM-dd HH:mm:ss}Z CRASH in {where}: {ex}\n\n";
            File.AppendAllText(Path.Combine(CrashDir, "opticalbeaconrx_crash.log"), text);
            File.AppendAllText(Path.Combine(CrashDir, "opticalbeaconrx.log"), $"{DateTime.UtcNow:HH:mm:ss}Z CRASH in {where}: {ex?.GetType().Name}: {ex?.Message}\n");
        }
        catch { }
    }
}
