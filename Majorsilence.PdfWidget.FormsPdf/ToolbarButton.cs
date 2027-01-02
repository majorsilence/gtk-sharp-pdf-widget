using System.Drawing;
using Majorsilence.Forms;
using Majorsilence.Forms.Drawing;
using Majorsilence.Forms.Drawing.Drawing2D;

namespace Majorsilence.PdfWidget.FormsPdf;

internal enum ToolbarIcon
{
    Open, Save, Print, First, Previous, Next, Last, ZoomOut, ZoomIn, Find
}

/// <summary>A flat, square button that draws its own line icon, so no image files or icon fonts are needed.</summary>
internal sealed class ToolbarButton : Button
{
    // Each icon is a set of polylines on a 20 x 20 grid.
    private static readonly Dictionary<ToolbarIcon, int[][]> Icons = new()
    {
        [ToolbarIcon.Open] = [[2, 16, 2, 4, 8, 4, 10, 6, 18, 6, 18, 16, 2, 16]],
        [ToolbarIcon.Save] = [[10, 3, 10, 12], [6, 8, 10, 12, 14, 8], [3, 13, 3, 17, 17, 17, 17, 13]],
        [ToolbarIcon.Print] = [[6, 7, 6, 3, 14, 3, 14, 7], [6, 14, 3, 14, 3, 7, 17, 7, 17, 14, 14, 14], [6, 11, 14, 11, 14, 17, 6, 17, 6, 11]],
        [ToolbarIcon.First] = [[6, 5, 6, 15], [14, 5, 9, 10, 14, 15]],
        [ToolbarIcon.Previous] = [[12, 5, 7, 10, 12, 15]],
        [ToolbarIcon.Next] = [[8, 5, 13, 10, 8, 15]],
        [ToolbarIcon.Last] = [[14, 5, 14, 15], [6, 5, 11, 10, 6, 15]],
        [ToolbarIcon.Find] = [[13, 8, 12, 5, 8, 3, 5, 5, 3, 8, 5, 12, 8, 13, 12, 12, 13, 8], [12, 12, 17, 17]],
        [ToolbarIcon.ZoomOut] = [[5, 10, 15, 10]],
        [ToolbarIcon.ZoomIn] = [[5, 10, 15, 10], [10, 5, 10, 15]]
    };

    private readonly ToolbarIcon icon;
    private bool hovered;
    private bool pressed;

    public ToolbarButton(ToolbarIcon icon, string description)
    {
        this.icon = icon;
        AccessibleName = description;
        Size = new Size(32, 32);
    }

    protected override void OnMouseEnter(EventArgs e)
    {
        base.OnMouseEnter(e);
        hovered = true;
        Invalidate();
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        hovered = pressed = false;
        Invalidate();
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        pressed = true;
        Invalidate();
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        pressed = false;
        Invalidate();
    }

    protected override void OnEnabledChanged(EventArgs e)
    {
        base.OnEnabledChanged(e);
        hovered = pressed = false;
        Invalidate();
    }

    protected override void OnGotFocus(EventArgs e)
    {
        base.OnGotFocus(e);
        Invalidate();
    }

    protected override void OnLostFocus(EventArgs e)
    {
        base.OnLostFocus(e);
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Palette.Toolbar);

        if (Enabled && (hovered || pressed || (Focused && ShowFocusCues)))
        {
            using var path = RoundedRectangle(new Rectangle(0, 0, Width - 1, Height - 1), 6);
            using var fill = new SolidBrush(pressed ? Palette.Pressed : Palette.Hover);
            g.FillPath(fill, path);
        }

        using var pen = new Pen(Enabled ? Palette.Icon : Palette.Disabled, 1.6f)
        {
            StartCap = LineCap.Round,
            EndCap = LineCap.Round,
            LineJoin = LineJoin.Round
        };

        int x = (Width - 20) / 2, y = (Height - 20) / 2;
        foreach (var line in Icons[icon])
        {
            var points = new Point[line.Length / 2];
            for (int i = 0; i < points.Length; i++) points[i] = new Point(x + line[i * 2], y + line[i * 2 + 1]);
            g.DrawLines(pen, points);
        }
    }

    private static GraphicsPath RoundedRectangle(Rectangle r, int radius)
    {
        int d = radius * 2;
        var path = new GraphicsPath();
        path.AddArc(r.Left, r.Top, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Top, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.Left, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }
}
