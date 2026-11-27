using System.Globalization;
using OpticalBeaconRx.Core;

namespace OpticalBeaconRx.UI;

/// <summary>
/// Timeline of recorded data (green) with a selectable period (blue). Wheel: zoom, right-drag: pan,
/// left-drag: select, double-click a green block: select it, double-click empty: show everything.
/// Grid and labels go from weeks to days, hours and minutes as you zoom.
/// </summary>
public sealed class TimelineControl : Control
{
    List<(long s, long e)> _runs = new();
    double _v0, _v1;                 // view, unix seconds
    long _sel0, _sel1;               // selection [sel0, sel1)
    int _dragX = -1; bool _selecting; double _pv0, _pv1; long _anchor;
    public event Action SelectionChanged;
    public long SelStart => _sel0;
    public long SelEnd => _sel1;

    public TimelineControl()
    {
        DoubleBuffered = true;
        BackColor = Color.FromArgb(20, 20, 20);
        Font = new Font("Segoe UI", 8);
        Height = 64;
    }

    public void SetRuns(List<(long s, long e)> runs)
    {
        _runs = runs;
        ShowAll();
    }

    public void ShowAll()
    {
        if (_runs.Count == 0) { var now = Unix(DateTime.UtcNow); _v0 = now - 86400; _v1 = now; }
        else
        {
            double a = _runs[0].s, b = _runs[^1].e, pad = Math.Max(600, (b - a) * 0.03);
            _v0 = a - pad; _v1 = b + pad;
        }
        Invalidate();
    }

    /// <summary>Set the selection (from the text boxes); keeps it in view.</summary>
    public void SetSelection(long a, long b)
    {
        _sel0 = Math.Min(a, b); _sel1 = Math.Max(a, b);
        if (_sel1 > _sel0 && (_sel0 < _v0 || _sel1 > _v1))
        {
            double pad = Math.Max(300, (_sel1 - _sel0) * 0.5);
            _v0 = Math.Min(_v0, _sel0 - pad); _v1 = Math.Max(_v1, _sel1 + pad);
        }
        Invalidate();
    }

    static long Unix(DateTime d) => (long)(d - DateTime.UnixEpoch).TotalSeconds;
    static DateTime Utc(double s) => DateTime.UnixEpoch.AddSeconds(s);

    Rectangle Bar => new(4, 4, Width - 8, Height - 22);
    double XtoT(int x) => _v0 + (x - Bar.Left) * (_v1 - _v0) / Math.Max(1, Bar.Width);
    float TtoX(double t) => (float)(Bar.Left + (t - _v0) / (_v1 - _v0) * Bar.Width);

    // snap a time to a sensible step for the current zoom (whole minutes when zoomed out)
    long Snap(double t)
    {
        double perPx = (_v1 - _v0) / Math.Max(1, Bar.Width);
        long step = perPx > 600 ? 3600 : perPx > 30 ? 60 : 1;
        return (long)(Math.Round(t / step) * step);
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        double t = XtoT(e.X), k = e.Delta > 0 ? 0.7 : 1 / 0.7;
        double a = t - (t - _v0) * k, b = t + (_v1 - t) * k;
        if (b - a < 120) return;                       // 2 min minimum
        if (b - a > 5 * 365 * 86400.0) return;
        _v0 = a; _v1 = b; Invalidate();
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        Focus();
        _dragX = e.X; _pv0 = _v0; _pv1 = _v1;
        _selecting = e.Button == MouseButtons.Left;
        if (_selecting) { _anchor = Snap(XtoT(e.X)); }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (_dragX < 0) { Invalidate(); return; }
        if (_selecting)
        {
            if (Math.Abs(e.X - _dragX) < 3) return;
            long t = Snap(XtoT(e.X));
            _sel0 = Math.Min(_anchor, t); _sel1 = Math.Max(_anchor, t);
            SelectionChanged?.Invoke();
        }
        else
        {
            double dt = (e.X - _dragX) * (_pv1 - _pv0) / Math.Max(1, Bar.Width);
            _v0 = _pv0 - dt; _v1 = _pv1 - dt;
        }
        Invalidate();
    }

    protected override void OnMouseUp(MouseEventArgs e) => _dragX = -1;

    protected override void OnMouseDoubleClick(MouseEventArgs e)
    {
        // select the block as drawn: runs joined across gaps narrower than ~4 px at this zoom
        double t = XtoT(e.X), tol = 4 * (_v1 - _v0) / Math.Max(1, Bar.Width);
        int i = _runs.FindIndex(r => t >= r.s - tol && t <= r.e + tol);
        if (i < 0) { ShowAll(); return; }
        int a = i, b = i;
        while (a > 0 && _runs[a].s - _runs[a - 1].e <= tol) a--;
        while (b < _runs.Count - 1 && _runs[b + 1].s - _runs[b].e <= tol) b++;
        _sel0 = _runs[a].s; _sel1 = _runs[b].e;
        SelectionChanged?.Invoke(); Invalidate();
    }

    protected override void OnPaintBackground(PaintEventArgs e) { }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(BackColor);
        var bar = Bar;
        double span = _v1 - _v0;
        if (span <= 0) return;

        // tick levels: pick the major/minor step from the zoom
        (double major, double minor, string fmt)[] levels =
        {
            (7 * 86400, 86400, "ddd dd MMM"),   // weeks (Mondays), day minor
            (86400, 6 * 3600, "ddd dd MMM"),
            (6 * 3600, 3600, "dd MMM HH:mm"),
            (3600, 900, "HH:mm"),
            (900, 300, "HH:mm"),
            (300, 60, "HH:mm"),
            (60, 10, "HH:mm:ss"),
        };
        // the largest step that still gives 3 or more ticks
        var lv = levels[^1];
        foreach (var l in levels) if (span / l.major >= 3) { lv = l; break; }

        using var minorPen = new Pen(Color.FromArgb(40, 40, 40));
        using var majorPen = new Pen(Color.FromArgb(80, 80, 80));
        // weeks start on Monday 00:00 UTC (unix day 0 was a Thursday)
        double Offset(double step) => step == 7 * 86400 ? 4 * 86400 : 0;
        if (span / lv.minor < bar.Width / 3)          // minor lines only when not too dense
            for (double t = Math.Floor((_v0 - Offset(lv.minor)) / lv.minor) * lv.minor + Offset(lv.minor); t <= _v1; t += lv.minor)
                g.DrawLine(minorPen, TtoX(t), bar.Top, TtoX(t), bar.Bottom);

        // data
        using var data = new SolidBrush(Color.FromArgb(70, 190, 90));
        foreach (var (s, en) in _runs)
        {
            if (en < _v0 || s > _v1) continue;
            float x0 = Math.Max(bar.Left, TtoX(s)), x1 = Math.Min(bar.Right, TtoX(en));
            g.FillRectangle(data, x0, bar.Top + 6, Math.Max(1, x1 - x0), bar.Height - 12);
        }

        float lastLabel = -1000;
        for (double t = Math.Floor((_v0 - Offset(lv.major)) / lv.major) * lv.major + Offset(lv.major); t <= _v1; t += lv.major)
        {
            float x = TtoX(t);
            if (x < bar.Left) continue;
            g.DrawLine(majorPen, x, bar.Top, x, bar.Bottom + 3);
            string lab = Utc(t).ToString(lv.fmt, CultureInfo.InvariantCulture);
            if (x - lastLabel < TextRenderer.MeasureText(lab, Font).Width + 8) continue;
            TextRenderer.DrawText(g, lab, Font, new Point((int)x + 2, bar.Bottom + 2), Color.Gray);
            lastLabel = x;
        }

        // selection
        if (_sel1 > _sel0)
        {
            float x0 = TtoX(_sel0), x1 = TtoX(_sel1);
            using var sel = new SolidBrush(Color.FromArgb(70, 80, 150, 255));
            g.FillRectangle(sel, x0, bar.Top, Math.Max(2, x1 - x0), bar.Height);
            using var sp = new Pen(Color.FromArgb(120, 170, 255));
            g.DrawLine(sp, x0, bar.Top, x0, bar.Bottom); g.DrawLine(sp, x1, bar.Top, x1, bar.Bottom);
        }

        // hover time
        var m = PointToClient(MousePosition);
        if (bar.Contains(m))
        {
            using var hp = new Pen(Color.FromArgb(100, 255, 255, 255));
            g.DrawLine(hp, m.X, bar.Top, m.X, bar.Bottom);
            string ht = Utc(XtoT(m.X)).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
            var sz = TextRenderer.MeasureText(ht, Font);
            int tx = Math.Min(m.X + 4, bar.Right - sz.Width);
            TextRenderer.DrawText(g, ht, Font, new Point(tx, bar.Top + 1), Color.White);
        }
        g.DrawRectangle(Pens.DimGray, bar);
    }

    protected override void OnMouseLeave(EventArgs e) => Invalidate();
}
