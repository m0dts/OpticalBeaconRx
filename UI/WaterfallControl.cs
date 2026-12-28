using System.Drawing.Imaging;

namespace OpticalBeaconRx.UI;

/// <summary>Spectrum (top) + scrolling waterfall (bottom) for a selectable frequency span.</summary>
public sealed class WaterfallControl : Control
{
    public double FMin { get; set; } = 0;
    public double FMax { get; set; } = 24000;
    public float DbMin { get; set; } = -140;
    public float DbMax { get; set; } = -60;
    public bool AutoScale { get; set; } = true;
    public double MarkerHz { get; set; } = double.NaN;
    public double SpectrumFraction { get; set; } = 0.3;
    public bool ShowWaterfall { get; set; } = true;
    /// <summary>Write the carrier's peak-to-noise ratio next to its peak (carrier = MarkerHz).</summary>
    public bool ShowCarrierSnr { get; set; }

    // ---- zoom: +/- buttons on the spectrum, span halves/doubles around the centre within the full range ----
    double _fullMin = 0, _fullMax = 24000, _centre = double.NaN;
    int _zoom;
    public int MaxZoom { get; set; } = 14;
    public int ZoomLevel { get => _zoom; set { _zoom = Math.Clamp(value, 0, MaxZoom); ApplyZoom(); } }
    public event Action ZoomChanged;
    Button _zIn, _zOut;
    bool _zoomButtons;
    public bool ZoomButtons
    {
        get => _zoomButtons;
        set
        {
            _zoomButtons = value;
            if (value && _zIn == null)
            {
                _zIn = MakeZoomButton("+", () => ZoomLevel = _zoom + 1);
                _zOut = MakeZoomButton("–", () => ZoomLevel = _zoom - 1);
                PlaceZoomButtons();
            }
            if (_zIn != null) { _zIn.Visible = value; _zOut.Visible = value; }
        }
    }

    Button MakeZoomButton(string text, Action click)
    {
        var b = new Button { Text = text, Width = 30, Height = 26, FlatStyle = FlatStyle.Flat, ForeColor = Color.Gainsboro,
                             BackColor = Color.FromArgb(45, 45, 45), Font = new Font("Segoe UI", 12, FontStyle.Bold), TabStop = false,
                             Padding = Padding.Empty, TextAlign = ContentAlignment.MiddleCenter, UseCompatibleTextRendering = true };
        b.FlatAppearance.BorderColor = Color.FromArgb(90, 90, 90);
        b.Click += (_, _) => click();
        Controls.Add(b);
        return b;
    }

    void PlaceZoomButtons()
    {
        if (_zIn == null) return;
        var s = SpecRect;
        _zIn.Location = new Point(s.Right - _zIn.Width - 4, s.Top + 4);
        _zOut.Location = new Point(_zIn.Left - _zOut.Width - 2, s.Top + 4);
    }

    protected override void OnResize(EventArgs e) { base.OnResize(e); PlaceZoomButtons(); }

    /// <summary>Set the full available range and the zoom centre; the visible span follows the zoom level.</summary>
    public void SetRange(double fullMin, double fullMax, double centre)
    {
        bool changed = fullMin != _fullMin || fullMax != _fullMax || centre != _centre;
        _fullMin = fullMin; _fullMax = Math.Max(fullMin + 1e-6, fullMax); _centre = centre;
        if (changed) ApplyZoom();
    }

    void ApplyZoom()
    {
        double full = _fullMax - _fullMin, sp = full / Math.Pow(2, _zoom);
        double c = double.IsNaN(_centre) ? (_fullMin + _fullMax) / 2 : _centre;
        c = Math.Clamp(c, _fullMin + sp / 2, _fullMax - sp / 2);
        double nmin = c - sp / 2, nmax = c + sp / 2;
        if (nmin != FMin || nmax != FMax) { FMin = nmin; FMax = nmax; Redraw(); }
        if (_zOut != null) { _zOut.Enabled = _zoom > 0; _zIn.Enabled = _zoom < MaxZoom; }
        Invalidate();
        ZoomChanged?.Invoke();
    }

    static string SpanText(double hz) =>
        hz >= 1000 ? $"{hz / 1000:0.##} kHz" : hz >= 1 ? $"{hz:0.###} Hz" : $"{hz * 1000:0.##} mHz";

    string _banner = "";
    /// <summary>Message shown over the spectrum when the view is not active (empty = none).</summary>
    public string Banner { get => _banner; set { value ??= ""; if (value != _banner) { _banner = value; Invalidate(); } } }

    double _progress = double.NaN;
    /// <summary>Progress (0..1) towards the next line, drawn as a thin bar under the spectrum. NaN = hidden.</summary>
    public double Progress
    {
        get => _progress;
        set { if (Math.Abs((double.IsNaN(value) ? -1 : value) - (double.IsNaN(_progress) ? -1 : _progress)) > 0.002) { _progress = value; Invalidate(); } }
    }
    /// <summary>Optional band to shade (e.g. the zoom band), NaN = none.</summary>
    public double HighlightMin { get; set; } = double.NaN;
    public double HighlightMax { get; set; } = double.NaN;

    Bitmap _wf;
    float[] _lastLine;     // resampled to pixel columns
    readonly int[] _palette = BuildPalette();
    readonly List<(DateTime t, int row)> _timeMarks = new();
    int _rowsSinceMark;

    public WaterfallControl()
    {
        DoubleBuffered = true;
        SetStyle(ControlStyles.ResizeRedraw | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint, true);
        BackColor = Color.Black;
    }

    const int LeftMargin = 50, BottomAxis = 18;

    Rectangle SpecRect => new(LeftMargin, 4, Math.Max(10, Width - LeftMargin - 4),
        Math.Max(20, ShowWaterfall ? (int)(Height * SpectrumFraction) - 4 : Height - BottomAxis - 8));
    Rectangle WfRect
    {
        get
        {
            var s = SpecRect;
            int top = s.Bottom + BottomAxis;
            return new Rectangle(s.Left, top, s.Width, Math.Max(10, Height - top - 2));
        }
    }

    // Raw lines (dB per bin) kept for as many rows as the waterfall shows, so a zoom or resize can redraw
    // the spectrum and waterfall from data instead of starting blank.
    readonly List<(float[] db, double hz, double start, DateTime t, bool mark)> _hist = new();

    public void Clear() { _wf?.Dispose(); _wf = null; _lastLine = null; _timeMarks.Clear(); _hist.Clear(); _rowsSinceMark = 0; Invalidate(); }

    /// <summary>Rebuild the waterfall and spectrum from the stored lines at the current frequency span.</summary>
    void Redraw()
    {
        _wf?.Dispose(); _wf = null; _lastLine = null; _timeMarks.Clear();
        var r = WfRect;
        if (_hist.Count == 0 || r.Width < 2 || r.Height < 2) { Invalidate(); return; }
        _wf = new Bitmap(r.Width, r.Height, PixelFormat.Format32bppRgb);
        using (var g = Graphics.FromImage(_wf)) g.Clear(Color.Black);
        int from = Math.Max(0, _hist.Count - r.Height);
        // dB scale from the stored lines at this span (the scale settles the same way as for live lines)
        if (AutoScale)
            for (int i = from; i < _hist.Count; i++) UpdateScale(Resample(_hist[i].db, _hist[i].hz, _hist[i].start, r.Width), i == from ? 1f : 0.3f);
        for (int i = from; i < _hist.Count; i++)
        {
            var h = _hist[i];
            var line = Resample(h.db, h.hz, h.start, r.Width);
            if (ShowWaterfall) ScrollAndDraw(line, h.mark ? h.t : null);
            _lastLine = line;
        }
        Invalidate();
    }

    /// <summary>Add a line of power (dB) per FFT bin with given Hz per bin.</summary>
    public void AddLine(float[] db, double hzPerBin) => AddLine(db, hzPerBin, 0);

    float[] Resample(float[] db, double hzPerBin, double startHz, int w)
    {
        var line = new float[w];
        for (int x = 0; x < w; x++)
        {
            double f0 = FMin + (FMax - FMin) * x / w, f1 = FMin + (FMax - FMin) * (x + 1) / w;
            double r0 = (f0 - startHz) / hzPerBin, r1 = (f1 - startHz) / hzPerBin;
            int b0 = (int)Math.Ceiling(r0 - 1e-9), b1 = (int)Math.Ceiling(r1 - 1e-9);
            if (b1 <= b0) { b0 = (int)Math.Round((r0 + r1) / 2); b1 = b0 + 1; }
            float m = -300;
            for (int b = b0; b < b1; b++) if (b >= 0 && b < db.Length && db[b] > m) m = db[b];
            line[x] = m;
        }
        return line;
    }

    void UpdateScale(float[] line, float k)
    {
        var sorted = line.Where(v => v > -299).OrderBy(v => v).ToArray();
        if (sorted.Length == 0) return;
        // Put the median noise level 1/8 of the way up the scale (dark blue on the waterfall) and the
        // strongest signal near the top; with noise only, a 40 dB minimum range keeps the noise dark.
        float noise = sorted[sorted.Length / 2], top = sorted[^1];
        float span = Math.Max((top + 3 - noise) * 8f / 7f, 40f);
        float lo = noise - span / 8f;
        DbMin = DbMin + (lo - DbMin) * k;
        DbMax = DbMax + (lo + span - DbMax) * k;
    }

    /// <summary>Add a line where db[k] is the power at startHz + k*hzPerBin.</summary>
    public void AddLine(float[] db, double hzPerBin, double startHz)
    {
        var r = WfRect;
        bool mark = ++_rowsSinceMark >= 60; if (mark) _rowsSinceMark = 0;
        var now = DateTime.UtcNow;
        _hist.Add((db, hzPerBin, startHz, now, mark));
        int keep = Math.Max(r.Height, 50);
        if (_hist.Count > keep + 64) _hist.RemoveRange(0, _hist.Count - keep);

        // window resized: rebuild from the stored lines at the new size
        if (ShowWaterfall && _wf != null && (_wf.Width != r.Width || _wf.Height != r.Height)) { Redraw(); return; }

        var line = Resample(db, hzPerBin, startHz, r.Width);
        // snap the scale on the first line (slow decimated FFTs may give only a few lines), then follow gently
        if (AutoScale) UpdateScale(line, _hist.Count <= 1 ? 1f : 0.3f);
        _lastLine = line;
        if (!ShowWaterfall) { Invalidate(); return; }

        if (_wf == null)
        {
            _wf = new Bitmap(r.Width, r.Height, PixelFormat.Format32bppRgb);
            using var g = Graphics.FromImage(_wf); g.Clear(Color.Black);
            _timeMarks.Clear();
        }
        ScrollAndDraw(line, mark ? now : null);
        Invalidate();
    }

    unsafe void ScrollAndDraw(float[] line, DateTime? mark)
    {
        var bd = _wf.LockBits(new Rectangle(0, 0, _wf.Width, _wf.Height), ImageLockMode.ReadWrite, PixelFormat.Format32bppRgb);
        try
        {
            int stride = bd.Stride;
            byte* p = (byte*)bd.Scan0;
            Buffer.MemoryCopy(p, p + stride, (long)stride * (_wf.Height - 1), (long)stride * (_wf.Height - 1));
            int* row = (int*)p;
            float span = Math.Max(1, DbMax - DbMin);
            for (int x = 0; x < _wf.Width && x < line.Length; x++)
            {
                int idx = (int)((line[x] - DbMin) / span * 255);
                row[x] = _palette[Math.Clamp(idx, 0, 255)];
            }
        }
        finally { _wf.UnlockBits(bd); }

        for (int i = 0; i < _timeMarks.Count; i++) _timeMarks[i] = (_timeMarks[i].t, _timeMarks[i].row + 1);
        _timeMarks.RemoveAll(m => m.row >= _wf.Height);
        if (mark.HasValue) _timeMarks.Add((mark.Value, 0));
    }

    static int[] BuildPalette()
    {
        var pal = new int[256];
        Color[] stops = { Color.Black, Color.FromArgb(0, 0, 140), Color.FromArgb(0, 160, 200), Color.FromArgb(40, 200, 40), Color.Yellow, Color.FromArgb(255, 80, 0), Color.White };
        for (int i = 0; i < 256; i++)
        {
            double pos = i / 255.0 * (stops.Length - 1);
            int s = Math.Min(stops.Length - 2, (int)pos);
            double f = pos - s;
            var a = stops[s]; var b = stops[s + 1];
            int r = (int)(a.R + (b.R - a.R) * f), g = (int)(a.G + (b.G - a.G) * f), bl = (int)(a.B + (b.B - a.B) * f);
            pal[i] = (r << 16) | (g << 8) | bl;
        }
        return pal;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Color.Black);
        var s = SpecRect; var w = WfRect;
        using var gridPen = new Pen(Color.FromArgb(50, 50, 50));
        using var font = new Font("Segoe UI", 8);

        // dB grid
        float span = Math.Max(1, DbMax - DbMin);
        float step = span > 60 ? 20 : span > 30 ? 10 : 5;
        for (float d = (float)Math.Ceiling(DbMin / step) * step; d <= DbMax; d += step)
        {
            int y = s.Bottom - (int)((d - DbMin) / span * s.Height);
            g.DrawLine(gridPen, s.Left, y, s.Right, y);
            g.DrawString($"{d:0}", font, Brushes.Gray, 2, y - 7);
        }
        // frequency axis
        double fspan = Math.Max(1e-6, FMax - FMin);
        double fstep = NiceStep(fspan / 8);
        for (double f = Math.Ceiling(FMin / fstep) * fstep; f <= FMax; f += fstep)
        {
            int x = s.Left + (int)((f - FMin) / fspan * s.Width);
            g.DrawLine(gridPen, x, s.Top, x, s.Bottom);
            // narrow spans (e.g. zoom): label in Hz with just enough decimals for the grid step; wide spans: kHz
            string lbl = fspan < 1000
                ? f.ToString(fstep >= 1 ? "0" : fstep >= 0.1 ? "0.0" : fstep >= 0.01 ? "0.00" : "0.000")
                : (f >= 1000 ? $"{f / 1000:0.###}k" : $"{f:0.###}");
            var lsz = g.MeasureString(lbl, font);
            g.DrawString(lbl, font, Brushes.Gray, x - lsz.Width / 2, s.Bottom + 2);
        }

        if (_lastLine != null && _lastLine.Length > 1)
        {
            var pts = new PointF[_lastLine.Length];
            for (int x = 0; x < _lastLine.Length; x++)
            {
                float y = s.Bottom - (_lastLine[x] - DbMin) / span * s.Height;
                pts[x] = new PointF(s.Left + x, Math.Clamp(y, s.Top, s.Bottom));
            }
            g.DrawLines(Pens.LightGreen, pts);
        }
        g.DrawRectangle(Pens.DimGray, s);

        if (!double.IsNaN(HighlightMin) && HighlightMax > HighlightMin)
        {
            int x0 = s.Left + (int)((Math.Max(HighlightMin, FMin) - FMin) / fspan * s.Width);
            int x1 = s.Left + (int)((Math.Min(HighlightMax, FMax) - FMin) / fspan * s.Width);
            using var hb = new SolidBrush(Color.FromArgb(50, 80, 160, 255));
            g.FillRectangle(hb, x0, s.Top, Math.Max(2, x1 - x0), s.Height);
        }
        if (ShowWaterfall && _wf != null) g.DrawImageUnscaled(_wf, w.Left, w.Top);

        // thin progress bar between the spectrum and the waterfall
        if (ShowWaterfall && !double.IsNaN(_progress))
        {
            int y = w.Top - 4;
            using var bg = new SolidBrush(Color.FromArgb(40, 40, 40));
            using var fg = new SolidBrush(Color.FromArgb(70, 150, 255));
            g.FillRectangle(bg, w.Left, y, w.Width, 3);
            g.FillRectangle(fg, w.Left, y, (int)(w.Width * Math.Clamp(_progress, 0, 1)), 3);
        }

        if (_zoomButtons && _zOut != null)
        {
            string st = "span " + SpanText(FMax - FMin) + (_zoom > 0 ? $"  (x{Math.Pow(2, _zoom):0})" : "");
            var sz = TextRenderer.MeasureText(st, font);
            TextRenderer.DrawText(g, st, font, new Point(_zOut.Left - sz.Width - 6, _zOut.Top + 6), Color.Gainsboro);
        }

        if (ShowCarrierSnr && _banner.Length == 0 && _hist.Count > 0) DrawCarrierSnr(g, s, span, fspan);

        // banner over the spectrum when the view is not active
        if (_banner.Length > 0)
        {
            using var bf = new Font("Segoe UI", 10, FontStyle.Bold);
            var sz = TextRenderer.MeasureText(_banner, bf);
            var box = new Rectangle(s.Left + (s.Width - sz.Width) / 2 - 12, s.Top + (s.Height - sz.Height) / 2 - 6, sz.Width + 24, sz.Height + 12);
            using var bb = new SolidBrush(Color.FromArgb(200, 40, 30, 0));
            g.FillRectangle(bb, box);
            using var bp = new Pen(Color.FromArgb(220, 255, 170, 40));
            g.DrawRectangle(bp, box);
            TextRenderer.DrawText(g, _banner, bf, box, Color.FromArgb(255, 200, 60), TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        }
        foreach (var m in _timeMarks)
        {
            int y = w.Top + m.row;
            g.DrawLine(Pens.DimGray, 0, y, w.Left - 2, y);
            g.DrawString(m.t.ToString("HH:mm"), font, Brushes.Gray, 2, y - 12);
        }

        if (!double.IsNaN(MarkerHz) && MarkerHz >= FMin && MarkerHz <= FMax)
        {
            int x = s.Left + (int)((MarkerHz - FMin) / fspan * s.Width);
            using var mp = new Pen(Color.FromArgb(160, 255, 60, 60)) { DashStyle = System.Drawing.Drawing2D.DashStyle.Dash };
            g.DrawLine(mp, x, s.Top, x, s.Bottom);
            g.DrawLine(mp, x, w.Top, x, w.Top + 6);
        }
    }

    float[] _snrLine; double _snrAt = double.NaN, _snr, _snrHz; float _snrPeak; bool _snrOk;   // last measurement, reused on repaints

    void DrawCarrierSnr(Graphics g, Rectangle s, float span, double fspan)
    {
        var h = _hist[^1];
        if (!ReferenceEquals(h.db, _snrLine) || !MarkerHz.Equals(_snrAt))
        {
            _snrLine = h.db; _snrAt = MarkerHz;
            _snrOk = Core.CarrierSnr.Measure(h.db, h.hz, h.start, MarkerHz, out _snr, out _snrHz, out _snrPeak);
        }
        if (!_snrOk || _snrHz < FMin || _snrHz > FMax) return;
        using var f = new Font("Segoe UI", 9, FontStyle.Bold);
        string txt = $"S/N {_snr:0.0} dB";
        var sz = TextRenderer.MeasureText(txt, f);
        int x = s.Left + (int)((_snrHz - FMin) / fspan * s.Width);
        int y = s.Bottom - (int)((_snrPeak - DbMin) / span * s.Height);
        int left = x + 12 + sz.Width > s.Right ? x - 12 - sz.Width : x + 12;
        var box = new Rectangle(left, Math.Clamp(y - sz.Height / 2, s.Top + 2, Math.Max(s.Top + 2, s.Bottom - sz.Height - 2)), sz.Width, sz.Height);
        using var bb = new SolidBrush(Color.FromArgb(190, 0, 0, 0));
        g.FillRectangle(bb, box);
        // noise alone reads up to about 10 dB (highest of a few bins): grey until there is really a carrier
        TextRenderer.DrawText(g, txt, f, box, _snr >= 10 ? Color.Yellow : Color.Gray, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
    }

    static double NiceStep(double raw)
    {
        double p = Math.Pow(10, Math.Floor(Math.Log10(raw)));
        double m = raw / p;
        return (m < 1.5 ? 1 : m < 3.5 ? 2 : m < 7.5 ? 5 : 10) * p;
    }
}
