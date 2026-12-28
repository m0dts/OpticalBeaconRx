using System.Globalization;
using OpticalBeaconRx.Core;

namespace OpticalBeaconRx.UI;

/// <summary>Long-period spectrum of the recorded baseband (coherent or averaged), like vtnspec.</summary>
public sealed class LongFftForm : Form
{
    readonly string _dir;
    double _carrier;                 // LO of the recordings in use
    readonly double _appLo;          // the main window's LO
    readonly ComboBox cbLo;
    readonly Label lblWarn;
    Dictionary<double, List<(long s, long e)>> _byLo = new();
    readonly BasebandStore _live;

    readonly TextBox dtStart, dtEnd;
    readonly ComboBox cbMode, cbSpan;
    readonly NumericUpDown nuRes, nuCentre;
    static readonly int[] Decims = { 1, 10, 100, 1000 };
    readonly Button btnRun, btnCancel, btnCsv, btnPng;
    readonly Label lblStatus, lblInfo;
    readonly SpectrumPlot plot;
    CancellationTokenSource _cts;
    LongSpectrum _spec;

    public LongFftForm(string dir, double carrierHz, BasebandStore live)
    {
        _dir = dir; _carrier = _appLo = carrierHz; _live = live;
        Text = "Long FFT - recorded baseband";
        cbLo = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 190 };
        lblWarn = new Label { AutoSize = true, ForeColor = Color.Firebrick, Font = new Font("Segoe UI", 9, FontStyle.Bold),
                              Margin = new Padding(8, 7, 0, 0) };
        Width = 1100; Height = 600; StartPosition = FormStartPosition.CenterParent;
        Font = new Font("Segoe UI", 9);

        TextBox Dt() => new() { Width = 135 };
        dtStart = Dt(); dtEnd = Dt();
        var btnLast = new Button { Text = "Last 1 h", AutoSize = true };
        var btnAll = new Button { Text = "All", AutoSize = true };
        cbMode = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 100 };
        cbMode.Items.AddRange(new object[] { "Coherent", "Averaged" });
        cbMode.SelectedIndex = 0;
        nuRes = new NumericUpDown { Minimum = 0.001m, Maximum = 10000, DecimalPlaces = 3, Value = 10, Width = 80, Enabled = false };
        cbSpan = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 170 };
        cbSpan.Items.AddRange(new object[] { "±50 Hz (100 S/s)", "±4 Hz (10 S/s)", "±0.4 Hz (1 S/s)", "±40 mHz (0.1 S/s)" });
        cbSpan.SelectedIndex = 0;
        nuCentre = new NumericUpDown { Minimum = 0, Maximum = 100000, DecimalPlaces = 4, Increment = 0.1m, Width = 95, Enabled = false,
                                       Value = (decimal)Math.Clamp(carrierHz, 0, 100000) };
        btnRun = new Button { Text = "Compute", AutoSize = true };
        btnCancel = new Button { Text = "Cancel", AutoSize = true, Enabled = false };
        btnCsv = new Button { Text = "Save CSV...", AutoSize = true, Enabled = false };
        btnPng = new Button { Text = "Save PNG...", AutoSize = true, Enabled = false };
        lblStatus = new Label { AutoSize = true, Margin = new Padding(8, 7, 0, 0) };

        Label L(string t) => new() { Text = t, AutoSize = true, Margin = new Padding(8, 7, 2, 0) };
        var top = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, WrapContents = true, Padding = new Padding(4) };
        // label + control kept together when the toolbar wraps
        Control P(params Control[] c)
        {
            var p = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, 0, 6, 0) };
            p.Controls.AddRange(c);
            return p;
        }
        top.Controls.AddRange(new Control[] { P(L("Recording LO"), cbLo), P(L("Start UTC"), dtStart), P(L("End UTC"), dtEnd), P(btnLast, btnAll),
            P(L("Span"), cbSpan), P(L("Centre (Hz)"), nuCentre),
            P(L("Mode"), cbMode), P(L("Resolution (mHz)"), nuRes), P(btnRun, btnCancel, btnCsv, btnPng), lblStatus, lblWarn });
        Width = 1250;
        lblInfo = new Label { Dock = DockStyle.Bottom, Height = 40, Font = new Font("Consolas", 9.5f), Padding = new Padding(6, 2, 0, 0) };
        plot = new SpectrumPlot { Dock = DockStyle.Fill };
        plot.ViewChanged += ShowInfo;
        timeline = new TimelineControl { Dock = DockStyle.Top, Height = 70 };
        lblSel = new Label { Dock = DockStyle.Top, Height = 20, Padding = new Padding(6, 3, 0, 0), ForeColor = Color.DimGray,
                             Text = "Scanning recordings..." };
        Controls.Add(plot); Controls.Add(lblInfo); Controls.Add(lblSel); Controls.Add(timeline); Controls.Add(top);
        Height = 680;

        // timeline <-> text boxes
        timeline.SelectionChanged += () =>
        {
            _syncing = true;
            SetT(dtStart, timeline.SelStart); SetT(dtEnd, timeline.SelEnd);
            _syncing = false;
            ShowSel();
        };
        EventHandler typed = (_, _) =>
        {
            if (_syncing || !GetT(dtStart, out long a) || !GetT(dtEnd, out long b)) return;
            timeline.SetSelection(a, b);
            ShowSel();
        };
        dtStart.TextChanged += typed; dtEnd.TextChanged += typed;

        cbMode.SelectedIndexChanged += (_, _) => nuRes.Enabled = cbMode.SelectedIndex == 1;
        cbSpan.SelectedIndexChanged += (_, _) => { nuCentre.Enabled = cbSpan.SelectedIndex > 0; CheckLo(); };
        nuCentre.ValueChanged += (_, _) => CheckLo();
        // right-click "zoom on peak" also sets the centre for a narrower span
        plot.PeakPicked += hz => nuCentre.Value = (decimal)Math.Round(hz, 4);
        void SetBoth(long a, long b)
        {
            _syncing = true; SetT(dtStart, a); SetT(dtEnd, b); _syncing = false;
            timeline.SetSelection(a, b); ShowSel();
        }
        btnLast.Click += (_, _) => { var (_, e) = Available(); if (e > 0) SetBoth(e - 3600, e); };
        btnAll.Click += (_, _) => { var (s, e) = Available(); if (e > 0) SetBoth(s, e); };
        btnRun.Click += async (_, _) => await Run();
        btnCancel.Click += (_, _) => _cts?.Cancel();
        btnCsv.Click += (_, _) => SaveCsv();
        btnPng.Click += (_, _) => SavePng();
        FormClosing += (_, _) => _cts?.Cancel();

        long now = Unix(DateTime.UtcNow);
        SetT(dtEnd, now); SetT(dtStart, now - 3600);
        Shown += async (_, _) => await ScanCoverage();
    }

    readonly TimelineControl timeline;
    readonly Label lblSel;
    List<(long s, long e)> _runs = new();
    bool _syncing;

    async Task ScanCoverage()
    {
        lblStatus.Text = "Scanning recordings...";
        _byLo = await Task.Run(() => Coverage.ScanAll(_dir, _live));
        cbLo.Items.Clear();
        foreach (var kv in _byLo.OrderByDescending(k => k.Value.Sum(r => r.e - r.s)))
            cbLo.Items.Add(new LoItem(kv.Key, kv.Value.Sum(r => r.e - r.s)));
        if (cbLo.Items.Count == 0) { lblStatus.Text = $"No .ebb recordings in {_dir}"; ShowSel(); CheckLo(); return; }
        // the main window's LO if it was recorded, else the LO with the most data
        int pick = 0;
        for (int i = 0; i < cbLo.Items.Count; i++) if (Math.Abs(((LoItem)cbLo.Items[i]).Lo - _appLo) < 1e-6) pick = i;
        cbLo.SelectedIndexChanged -= LoChanged; cbLo.SelectedIndexChanged += LoChanged;
        cbLo.SelectedIndex = pick;
        LoChanged(null, null);
    }

    sealed record LoItem(double Lo, long Seconds)
    {
        public override string ToString() => $"{Lo.ToString("0.###", CultureInfo.InvariantCulture)} Hz  ({Seconds / 3600.0:0.#} h)";
    }

    void LoChanged(object sender, EventArgs e)
    {
        if (cbLo.SelectedItem is not LoItem it) return;
        _carrier = it.Lo;
        _runs = _byLo[it.Lo];
        timeline.SetRuns(_runs);
        if (Math.Abs((double)nuCentre.Value - _carrier) > 45) nuCentre.Value = (decimal)_carrier;
        var (a0, a1) = Available();
        _syncing = true;
        SetT(dtEnd, a1); SetT(dtStart, Math.Max(a0, a1 - 3600));
        _syncing = false;
        timeline.SetSelection(Math.Max(a0, a1 - 3600), a1);
        long tot = _runs.Sum(r => r.e - r.s);
        lblStatus.Text = $"LO {_carrier:0.###} Hz: {Utc(a0):yyyy-MM-dd HH:mm} to {Utc(a1):yyyy-MM-dd HH:mm} UTC, {tot / 3600.0:0.#} h in {_runs.Count} blocks";
        ShowSel(); CheckLo();
    }

    /// <summary>Red warning when the main window's LO or the Centre is outside the recorded band.</summary>
    void CheckLo()
    {
        var w = new List<string>();
        if (_byLo.Count > 0 && !_byLo.Keys.Any(k => Math.Abs(k - _appLo) < 1e-6))
            w.Add($"The receiver's LO ({_appLo:0.###} Hz) matches no recording");
        else if (Math.Abs(_appLo - _carrier) > 1e-6)
            w.Add($"Showing recordings at LO {_carrier:0.###} Hz, not the receiver's {_appLo:0.###} Hz");
        if (cbSpan.SelectedIndex > 0 && Math.Abs((double)nuCentre.Value - _carrier) > 45)
            w.Add($"Centre is outside the recorded band ({_carrier - 45:0.#} to {_carrier + 45:0.#} Hz)");
        lblWarn.Text = string.Join(".  ", w);
    }

    void ShowSel()
    {
        if (!GetT(dtStart, out long a) || !GetT(dtEnd, out long b) || b <= a) { lblSel.Text = ""; return; }
        long have = Coverage.PresentIn(_runs, a, b);
        var ts = TimeSpan.FromSeconds(b - a);
        string dur = ts.TotalDays >= 1 ? $"{(int)ts.TotalDays} d {ts.Hours} h {ts.Minutes} min" :
                     ts.TotalHours >= 1 ? $"{(int)ts.TotalHours} h {ts.Minutes} min" : $"{ts.Minutes} min {ts.Seconds} s";
        lblSel.Text = $"Selected {dur} ({have / 3600.0:0.##} h recorded, {have * 100.0 / (b - a):0}%).   " +
                      "Timeline: drag to select, double-click a green block to select it, wheel to zoom, right-drag to pan, double-click empty to show all.";
    }

    static DateTime Utc(long s) => DateTime.UnixEpoch.AddSeconds(s);
    static void SetT(TextBox t, long s) => t.Text = Utc(s).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
    static bool GetT(TextBox t, out long s)
    {
        s = 0;
        if (!DateTime.TryParse(t.Text.Trim().TrimEnd('Z', 'z'), CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var d)) return false;
        s = Unix(d);
        return true;
    }
    static long Unix(DateTime d) => (long)(DateTime.SpecifyKind(d, DateTimeKind.Utc) - DateTime.UnixEpoch).TotalSeconds;

    /// <summary>First and last recorded second (files for this carrier plus the live buffer).</summary>
    (long first, long last) Available() => _runs.Count == 0 ? (0, 0) : (_runs[0].s, _runs[^1].e);

    async Task Run()
    {
        if (!GetT(dtStart, out long s0) || !GetT(dtEnd, out long s1)) { lblStatus.Text = "Times must be UTC, yyyy-MM-dd HH:mm:ss"; return; }
        if (s1 - s0 < 10) { lblStatus.Text = "End must be after start."; return; }
        bool coh = cbMode.SelectedIndex == 0;
        double res = (double)nuRes.Value / 1000;
        int decim = Decims[cbSpan.SelectedIndex];
        double centre = (double)nuCentre.Value;
        if (decim > 1 && Math.Abs(centre - _carrier) > 45)
        { lblStatus.Text = $"Centre must be within ±45 Hz of the recording LO ({_carrier:0.###} Hz)."; return; }
        if (cbLo.SelectedItem == null) { lblStatus.Text = "No recordings to analyse."; return; }
        _cts = new CancellationTokenSource(); var ct = _cts.Token;
        btnRun.Enabled = false; btnCancel.Enabled = true;
        lblStatus.Text = "Loading recordings...";
        var prog = new Progress<double>(p => lblStatus.Text = $"Computing... {p * 100:0}%");
        try
        {
            double lo = _carrier;
            var spec = await Task.Run(() =>
            {
                var st = BasebandStore.LoadFolder(_dir, s0, s1 - s0, lo, null);
                if (_live != null && Math.Abs(_live.CarrierHz - lo) < 1e-6) st.MergeFrom(_live);
                st.CarrierHz = lo;
                return LongSpectrum.Compute(st, s0, s1, coh, res, decim, centre, p => ((IProgress<double>)prog).Report(p), ct);
            }, ct);
            _spec = spec;
            plot.SetSpectrum(spec);
            btnCsv.Enabled = btnPng.Enabled = true;
            lblStatus.Text = $"{(coh ? "Coherent" : $"Averaged {spec.Averages} x")}, {spec.HzPerBin * 1000:0.######} mHz bins, " +
                             (decim > 1 ? $"{spec.SampleRate:0.###} S/s, " : "") +
                             $"{spec.SecondsPresent} of {spec.SecondsTotal} s present";
        }
        catch (OperationCanceledException) { lblStatus.Text = "Cancelled."; }
        catch (Exception ex) { lblStatus.Text = ex.Message; }
        finally { btnRun.Enabled = true; btnCancel.Enabled = false; }
    }

    void ShowInfo()
    {
        if (_spec == null) { lblInfo.Text = ""; return; }
        var (hz, db, snrBin, snr1) = _spec.Peak(plot.FMin, plot.FMax);
        string cur = double.IsNaN(plot.CursorHz) ? "" :
            $"   cursor {plot.CursorHz:0.000000} Hz  {plot.CursorDb:0.0} dB";
        lblInfo.Text = $"Peak in view: {hz:0.000000} Hz ({(hz - _carrier) * 1000:+0.000;-0.000} mHz from LO)  {db:0.0} dB   " +
                       (double.IsNaN(snrBin) ? "S/N -- (too few points)" : $"S/N {snrBin:0.0} dB in bin, {snr1:0.0} dB in 1 Hz") + $"{cur}\r\n" +
                       "Wheel: zoom   drag: pan   double-click: whole span   right-click: zoom on peak (and set it as Centre)";
    }

    void SaveCsv()
    {
        using var d = new SaveFileDialog { Filter = "CSV|*.csv", FileName = $"longfft_{Utc(_spec.StartUtc):yyyyMMdd_HHmmss}.csv" };
        if (d.ShowDialog(this) != DialogResult.OK) return;
        int a = Math.Clamp(_spec.BinOf(plot.FMin), 0, _spec.Db.Length - 1), b = Math.Clamp(_spec.BinOf(plot.FMax), 0, _spec.Db.Length - 1);
        using var w = new StreamWriter(d.FileName);
        w.WriteLine("hz,db");
        for (int i = a; i <= b; i++)
            w.WriteLine(_spec.FreqOf(i).ToString("0.0000000", CultureInfo.InvariantCulture) + "," + _spec.Db[i].ToString("0.00", CultureInfo.InvariantCulture));
        lblStatus.Text = $"Saved {b - a + 1} bins (the zoomed view) to {Path.GetFileName(d.FileName)}";
    }

    void SavePng()
    {
        using var d = new SaveFileDialog { Filter = "PNG|*.png", FileName = $"longfft_{Utc(_spec.StartUtc):yyyyMMdd_HHmmss}.png" };
        if (d.ShowDialog(this) != DialogResult.OK) return;
        using var bmp = new Bitmap(plot.Width, plot.Height);
        plot.DrawToBitmap(bmp, new Rectangle(0, 0, plot.Width, plot.Height));
        bmp.Save(d.FileName);
    }
}

/// <summary>dB vs frequency plot with wheel zoom, drag pan and a cursor readout.</summary>
public sealed class SpectrumPlot : Control
{
    LongSpectrum _s;
    public double FMin, FMax;
    public double CursorHz = double.NaN, CursorDb;
    public event Action ViewChanged;
    public event Action<double> PeakPicked;
    int _dragX = -1; double _dragF0, _dragF1;
    Rectangle _area;

    public SpectrumPlot()
    {
        DoubleBuffered = true;
        BackColor = Color.Black;
        Font = new Font("Segoe UI", 8);
    }

    public void SetSpectrum(LongSpectrum s)
    {
        _s = s;
        SetView(s.CentreHz - s.UsableHalfSpan, s.CentreHz + s.UsableHalfSpan);
    }

    void SetView(double a, double b)
    {
        double full0 = _s.FreqOf(0), full1 = _s.FreqOf(_s.Db.Length - 1);
        double minSpan = 20 * _s.HzPerBin;
        if (b - a < minSpan) { double c = (a + b) / 2; a = c - minSpan / 2; b = c + minSpan / 2; }
        if (b - a > full1 - full0) { a = full0; b = full1; }
        if (a < full0) { b += full0 - a; a = full0; }
        if (b > full1) { a -= b - full1; b = full1; }
        FMin = a; FMax = b;
        Invalidate(); ViewChanged?.Invoke();
    }

    double XtoF(int x) => FMin + (x - _area.Left) * (FMax - FMin) / Math.Max(1, _area.Width);

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        if (_s == null) return;
        double f = XtoF(e.X), k = e.Delta > 0 ? 0.6 : 1 / 0.6;
        SetView(f - (f - FMin) * k, f + (FMax - f) * k);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        Focus();
        if (_s == null) return;
        if (e.Button == MouseButtons.Left) { _dragX = e.X; _dragF0 = FMin; _dragF1 = FMax; }
        else if (e.Button == MouseButtons.Right)
        {
            var (hz, _, _, _) = _s.Peak(FMin, FMax);
            double span = Math.Max(40 * _s.HzPerBin, 1.5 / _s.WindowSec * 40);
            SetView(hz - span / 2, hz + span / 2);
            PeakPicked?.Invoke(hz);
        }
    }

    protected override void OnMouseUp(MouseEventArgs e) => _dragX = -1;
    protected override void OnDoubleClick(EventArgs e) { if (_s != null) SetView(_s.CentreHz - _s.UsableHalfSpan, _s.CentreHz + _s.UsableHalfSpan); }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (_s == null) return;
        if (_dragX >= 0)
        {
            double df = (e.X - _dragX) * (_dragF1 - _dragF0) / Math.Max(1, _area.Width);
            SetView(_dragF0 - df, _dragF1 - df);
            return;
        }
        if (_area.Contains(e.Location))
        {
            CursorHz = XtoF(e.X);
            int i = Math.Clamp(_s.BinOf(CursorHz), 0, _s.Db.Length - 1);
            CursorDb = _s.Db[i];
        }
        else CursorHz = double.NaN;
        Invalidate(); ViewChanged?.Invoke();
    }

    protected override void OnPaintBackground(PaintEventArgs e) { }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(BackColor);
        _area = new Rectangle(52, 10, Math.Max(10, Width - 64), Math.Max(10, Height - 34));
        if (_s == null)
        {
            TextRenderer.DrawText(g, "Choose a period and click Compute.", Font, _area, Color.Gray,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            return;
        }
        int a = Math.Clamp(_s.BinOf(FMin), 0, _s.Db.Length - 1), b = Math.Clamp(_s.BinOf(FMax), 0, _s.Db.Length - 1);
        int w = _area.Width;
        // per-column max over the bins in that column (so narrow lines never vanish)
        var colMax = new float[w];
        for (int x = 0; x < w; x++) colMax[x] = float.MinValue;
        for (int i = a; i <= b; i++)
        {
            int x = (int)((_s.FreqOf(i) - FMin) / (FMax - FMin) * (w - 1));
            if (x < 0 || x >= w) continue;
            if (_s.Db[i] > colMax[x]) colMax[x] = _s.Db[i];
        }
        // fill empty columns when zoomed in (fewer bins than pixels)
        for (int x = 1; x < w; x++) if (colMax[x] == float.MinValue) colMax[x] = colMax[x - 1];
        var vis = new List<float>();
        for (int x = 0; x < w; x++) if (colMax[x] > float.MinValue) vis.Add(colMax[x]);
        if (vis.Count == 0) return;
        vis.Sort();
        float top = vis[^1] + 3, floor = vis[vis.Count / 10] - 6;
        if (top - floor < 20) floor = top - 20;

        using var grid = new Pen(Color.FromArgb(50, 50, 50));
        // y grid every 10 dB
        for (float db = (float)Math.Ceiling(floor / 10) * 10; db <= top; db += 10)
        {
            int y = Y(db, floor, top);
            g.DrawLine(grid, _area.Left, y, _area.Right, y);
            TextRenderer.DrawText(g, db.ToString("0"), Font, new Rectangle(0, y - 7, _area.Left - 4, 14), Color.Gray, TextFormatFlags.Right);
        }
        // x grid: nice step
        double span = FMax - FMin, step = Math.Pow(10, Math.Floor(Math.Log10(span / 6)));
        if (span / step > 12) step *= 5; else if (span / step > 6) step *= 2;
        string fmt = step >= 1 ? "0" : "0." + new string('0', Math.Min(9, (int)Math.Ceiling(-Math.Log10(step))));
        for (double f = Math.Ceiling(FMin / step) * step; f <= FMax; f += step)
        {
            int x = _area.Left + (int)((f - FMin) / span * w);
            g.DrawLine(grid, x, _area.Top, x, _area.Bottom);
            TextRenderer.DrawText(g, f.ToString(fmt, CultureInfo.InvariantCulture), Font, new Point(x - 30, _area.Bottom + 3), Color.Gray);
        }
        // LO marker
        if (_s.CarrierHz >= FMin && _s.CarrierHz <= FMax)
        {
            int x = _area.Left + (int)((_s.CarrierHz - FMin) / span * w);
            using var lo = new Pen(Color.FromArgb(120, 200, 120, 0)) { DashStyle = System.Drawing.Drawing2D.DashStyle.Dash };
            g.DrawLine(lo, x, _area.Top, x, _area.Bottom);
        }
        // trace
        using var pen = new Pen(Color.FromArgb(120, 230, 120));
        var pts = new List<Point>(w);
        for (int x = 0; x < w; x++)
        {
            if (colMax[x] == float.MinValue) continue;
            pts.Add(new Point(_area.Left + x, Y(colMax[x], floor, top)));
        }
        if (pts.Count > 1) g.DrawLines(pen, pts.ToArray());
        // peak marker
        var (hz, pdb, _, _) = _s.Peak(FMin, FMax);
        int px = _area.Left + (int)((hz - FMin) / span * w), py = Y((float)pdb, floor, top);
        using var pk = new Pen(Color.Orange);
        g.DrawLine(pk, px, py - 12, px, py - 3);
        // cursor
        if (!double.IsNaN(CursorHz))
        {
            int cx = _area.Left + (int)((CursorHz - FMin) / span * w);
            using var cp = new Pen(Color.FromArgb(90, 255, 255, 255));
            g.DrawLine(cp, cx, _area.Top, cx, _area.Bottom);
        }
        g.DrawRectangle(Pens.DimGray, _area);
    }

    int Y(float db, float floor, float top) =>
        _area.Bottom - (int)Math.Clamp((db - floor) / (top - floor) * _area.Height, 0, _area.Height);
}
