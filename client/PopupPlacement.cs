using System;
using System.Drawing;

namespace Desk;

// All coordinates are physical desktop pixels, including negative monitor origins.
public sealed class PopupPlacement
{
    public Point? Pin { get; private set; }
    Point? grabOffset;
    public bool Dragging => grabOffset.HasValue;

    public void Reset()
    {
        EndDrag();
        Pin = null;
    }

    public void BeginDrag(Point cursor, Point origin) =>
        grabOffset = new Point(cursor.X - origin.X, cursor.Y - origin.Y);

    public void DragTo(Point cursor, Rectangle work, Size size)
    {
        if (grabOffset is not Point offset) return;
        Pin = Clamp(new Point(cursor.X - offset.X, cursor.Y - offset.Y), work, size);
    }

    public void EndDrag() => grabOffset = null;

    public Point Locate(Rectangle display, Rectangle work, Size size)
    {
        // A temporarily larger answer may need to move inward. Don't overwrite
        // the user's preferred origin when clamping the current layout.
        var point = Pin ?? new Point(display.Left + (display.Width - size.Width) / 2,
                                    display.Top + (display.Height - size.Height) / 2);
        return Clamp(point, work, size);
    }

    static Point Clamp(Point p, Rectangle work, Size size) =>
        new Point(Math.Clamp(p.X, work.Left, Math.Max(work.Left, work.Right - size.Width)),
                  Math.Clamp(p.Y, work.Top, Math.Max(work.Top, work.Bottom - size.Height)));
}
