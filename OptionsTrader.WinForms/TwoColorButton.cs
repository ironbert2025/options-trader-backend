namespace OptionsTrader.WinForms;

// A Button whose label is made of pieces with their own colors (e.g. "DZ" green, "/" gray, "SZ" red) — a plain Button has a single ForeColor.
// The face (background color, border, hover / pressed look) is the normal button's; only the text is drawn here, centered. Its Text stays empty
// (the pieces are the label; AccessibleName carries the joined text for screen readers).
internal sealed class TwoColorButton : Button
{
    private static readonly TextFormatFlags Flags = TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine;
    private readonly (string Text, Color Color)[] _parts;

    public TwoColorButton(params (string Text, Color Color)[] parts)
    {
        _parts = parts;
        AccessibleName = string.Concat(parts.Select(p => p.Text));
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e); // the button's face
        var widths = _parts.Select(p => TextRenderer.MeasureText(e.Graphics, p.Text, Font, Size.Empty, Flags).Width).ToArray();
        var x = (Width - widths.Sum()) / 2;
        var y = (Height - TextRenderer.MeasureText(e.Graphics, "Ag", Font, Size.Empty, Flags).Height) / 2;
        for (var i = 0; i < _parts.Length; i++)
        {
            TextRenderer.DrawText(e.Graphics, _parts[i].Text, Font, new Point(x, y), _parts[i].Color, Flags);
            x += widths[i];
        }
    }
}
