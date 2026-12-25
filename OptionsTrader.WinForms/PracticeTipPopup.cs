namespace OptionsTrader.WinForms;

// The hover tooltip of the practice's orange Ask: a small borderless window that is drawn by hand (3 colored lines) and placed next to the cursor.
// It replaces WinForms' ToolTip, which is unreliable when shown by hand on a grid that is rebuilt on every refresh. This window never takes the
// focus (WS_EX_NOACTIVATE), is not in the taskbar / Alt+Tab (WS_EX_TOOLWINDOW) and lets the mouse pass through (WS_EX_TRANSPARENT), so showing it
// can never steal the click or make the grid think the mouse left the cell.
internal sealed class PracticeTipPopup : Form
{
    private const int WS_EX_TRANSPARENT = 0x20;
    private const int WS_EX_TOOLWINDOW = 0x80;
    private const int WS_EX_NOACTIVATE = 0x08000000;

    private static readonly Color PanelBack = Color.FromArgb(19, 23, 34);
    private static readonly Font TipFont = new("Segoe UI", 9f);
    private static readonly TextFormatFlags Flags = TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine;
    private List<List<(string Text, Color Color)>> _lines = new();

    public PracticeTipPopup()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        BackColor = PanelBack;
        AutoScaleMode = AutoScaleMode.None;
        DoubleBuffered = true;
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW | WS_EX_TRANSPARENT;
            return cp;
        }
    }

    // Sets the content and resizes the window to fit it.
    public void SetLines(List<List<(string Text, Color Color)>> lines)
    {
        _lines = lines;
        ClientSize = Measure(lines);
        Invalidate();
    }

    // Size of the panel with these lines.
    public static Size Measure(List<List<(string Text, Color Color)>> lines)
    {
        var width = 0;
        foreach (var line in lines)
            width = Math.Max(width, line.Sum(seg => TextRenderer.MeasureText(seg.Text, TipFont, Size.Empty, Flags).Width));
        return new Size(width + 16, lines.Count * (TipFont.Height + 2) + 10);
    }

    // The panel drawn on any surface (the window itself, or beside the options grid in a note's picture).
    public static void DrawPanel(Graphics g, List<List<(string Text, Color Color)>> lines, Point origin)
    {
        var size = Measure(lines);
        using (var back = new SolidBrush(PanelBack)) g.FillRectangle(back, new Rectangle(origin, size));
        using (var border = new Pen(Color.FromArgb(70, 76, 92))) g.DrawRectangle(border, origin.X, origin.Y, size.Width - 1, size.Height - 1);
        var y = origin.Y + 5;
        foreach (var line in lines)
        {
            var x = origin.X + 8;
            foreach (var (text, color) in line)
            {
                TextRenderer.DrawText(g, text, TipFont, new Point(x, y), color, PanelBack, Flags);
                x += TextRenderer.MeasureText(text, TipFont, Size.Empty, Flags).Width;
            }
            y += TipFont.Height + 2;
        }
    }

    // Next to the cursor (screen coordinates), kept inside the working area of that screen: to the left / above when it would not fit.
    public void PlaceNear(Point cursor)
    {
        var area = Screen.FromPoint(cursor).WorkingArea;
        var x = cursor.X + 16;
        var y = cursor.Y + 20;
        if (x + Width > area.Right) x = Math.Max(area.Left, cursor.X - 16 - Width);
        if (y + Height > area.Bottom) y = Math.Max(area.Top, cursor.Y - 8 - Height);
        Location = new Point(x, y);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        DrawPanel(e.Graphics, _lines, Point.Empty);
    }
}
