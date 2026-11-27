using OpticalBeaconRx.Core;

namespace OpticalBeaconRx.UI;

/// <summary>Decode quality: carrier level, phase and S/N (1 Hz) per block, stacked, against UTC time.</summary>
public sealed class QualityPlot : Control
{
    List<EbNautCodec.QualityBlock> _blocks = new();
    DateTime _start;
    double _duration;
    string _title = "Decode a message to see its quality over time";

    public QualityPlot()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        BackColor = Color.Black;
        Font = new Font("Segoe UI", 8);
    }

    public void SetData(string title, DateTime start, double durationSec, List<EbNautCodec.QualityBlock> blocks)
    {
        _title = title; _start = start; _duration = durationSec; _blocks = blocks ?? new();
        Invalidate();
    }

    protected override void OnPaintBackground(PaintEventArgs e) { }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(BackColor);
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        TextRenderer.DrawText(g, _title, Font, new Point(6, 2), Color.LightGray);
        var ok = _blocks.Where(b => !double.IsNaN(b.Level)).ToList();
        if (ok.Count == 0 || _duration <= 0) return;

        const int left = 58, right = 10, top = 20, bottom = 18, gap = 8;
        int h = Height - top - bottom - 2 * gap;
        if (h < 60 || Width < left + right + 50) return;
        int ph = h / 3;
        var areas = new[]
        {
            new Rectangle(left, top, Width - left - right, ph),
            new Rectangle(left, top + ph + gap, Width - left - right, ph),
            new Rectangle(left, top + 2 * (ph + gap), Width - left - right, ph)
        };

        double maxLev = ok.Max(b => b.Level) * 1.15; if (maxLev <= 0) maxLev = 1;
        var snr = ok.Select(b => b.Snr1HzDb).Where(v => !double.IsInfinity(v)).ToList();
        double sMin = Math.Floor((snr.Count > 0 ? snr.Min() : 0) / 5) * 5 - 5, sMax = Math.Ceiling((snr.Count > 0 ? snr.Max() : 10) / 5) * 5 + 5;

        Panel(g, areas[0], "Level", 0, maxLev, ok, b => b.Level, Color.FromArgb(90, 200, 255), v => v.ToString("0.000"));
        Panel(g, areas[1], "Phase °", -180, 180, ok, b => b.PhaseDeg, Color.FromArgb(255, 200, 80), v => v.ToString("0"), new[] { -180.0, -90, 0, 90, 180 });
        Panel(g, areas[2], "S/N 1Hz dB", sMin, sMax, ok, b => b.Snr1HzDb, Color.FromArgb(120, 230, 120), v => v.ToString("0"));

        // time axis (UTC) under the bottom panel
        var a = areas[2];
        double step = NiceStep(_duration / 6);
        using var grid = new Pen(Color.FromArgb(45, 45, 45));
        for (double t = 0; t <= _duration + 1e-9; t += step)
        {
            int x = a.Left + (int)(t / _duration * a.Width);
            foreach (var r in areas) g.DrawLine(grid, x, r.Top, x, r.Bottom);
            TextRenderer.DrawText(g, _start.AddSeconds(t).ToString("HH:mm"), Font, new Point(x - 14, a.Bottom + 2), Color.Gray);
        }
    }

    void Panel(Graphics g, Rectangle r, string name, double min, double max, List<EbNautCodec.QualityBlock> data,
               Func<EbNautCodec.QualityBlock, double> sel, Color col, Func<double, string> fmt, double[] ticks = null)
    {
        using var border = new Pen(Color.FromArgb(70, 70, 70));
        using var grid = new Pen(Color.FromArgb(40, 40, 40));
        g.DrawRectangle(border, r);
        ticks ??= new[] { min, (min + max) / 2, max };
        foreach (var t in ticks)
        {
            int y = r.Bottom - (int)((t - min) / (max - min) * r.Height);
            g.DrawLine(grid, r.Left, y, r.Right, y);
            TextRenderer.DrawText(g, fmt(t), Font, new Rectangle(0, y - 7, r.Left - 4, 14), Color.Gray, TextFormatFlags.Right);
        }
        TextRenderer.DrawText(g, name, Font, new Point(r.Left + 4, r.Top + 2), col);

        // each block drawn as a bar spanning its time, plus a connecting line through the centres
        double blk = data.Count > 1 ? data[1].StartSec - data[0].StartSec : _duration;
        var pts = new List<PointF>();
        using var brush = new SolidBrush(Color.FromArgb(70, col));
        using var pen = new Pen(col, 1.5f);
        foreach (var b in data)
        {
            double v = sel(b);
            if (double.IsNaN(v) || double.IsInfinity(v)) continue;
            float x0 = r.Left + (float)(b.StartSec / _duration * r.Width);
            float x1 = r.Left + (float)(Math.Min(_duration, b.StartSec + blk) / _duration * r.Width);
            float y = r.Bottom - (float)((Math.Clamp(v, min, max) - min) / (max - min) * r.Height);
            g.FillRectangle(brush, x0, y - 1, Math.Max(1, x1 - x0 - 1), 3);
            pts.Add(new PointF((x0 + x1) / 2, y));
        }
        if (pts.Count > 1) g.DrawLines(pen, pts.ToArray());
    }

    static double NiceStep(double raw)
    {
        double p = Math.Pow(10, Math.Floor(Math.Log10(Math.Max(raw, 1e-9))));
        double m = raw / p;
        // prefer minute-friendly steps
        double s = (m < 1.5 ? 1 : m < 3.5 ? 2 : m < 7.5 ? 5 : 10) * p;
        foreach (var c in new[] { 30.0, 60, 120, 300, 600, 900, 1800, 3600 }) if (c >= s) return c;
        return s;
    }
}
