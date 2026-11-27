namespace OpticalBeaconRx.UI;

/// <summary>Flicker-free multi-line status text: double-buffered, repaints only when the text changes.</summary>
public sealed class StatusBarControl : Control
{
    string _text = "";

    public StatusBarControl()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        BackColor = Color.FromArgb(30, 30, 30);
        ForeColor = Color.LightGray;
        Font = new Font("Consolas", 9);
    }

    public string StatusText
    {
        get => _text;
        set { value ??= ""; if (value == _text) return; _text = value; Invalidate(); }
    }

    /// <summary>Optional warning shown in amber on its own after the main text.</summary>
    string _warn = "";
    public string Warning
    {
        get => _warn;
        set { value ??= ""; if (value == _warn) return; _warn = value; Invalidate(); }
    }

    protected override void OnPaintBackground(PaintEventArgs e) { }   // painted in OnPaint: no erase flash

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        using (var b = new SolidBrush(BackColor)) g.FillRectangle(b, ClientRectangle);
        var flags = TextFormatFlags.Left | TextFormatFlags.Top | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis;
        int y = 4, lh = TextRenderer.MeasureText("Ag", Font).Height;
        foreach (var line in _text.Split('\n'))
        {
            TextRenderer.DrawText(g, line, Font, new Rectangle(6, y, Width - 12, lh), ForeColor, flags);
            y += lh;
        }
        if (!string.IsNullOrEmpty(Warning))
            TextRenderer.DrawText(g, Warning, Font, new Rectangle(6, y, Width - 12, lh), Color.Orange, flags);
    }
}
