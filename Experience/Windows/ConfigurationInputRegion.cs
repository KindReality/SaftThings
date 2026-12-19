using System.Drawing;
using System.Drawing.Drawing2D;

namespace Experience;

// Native window regions work across processes. Keep the GPU composition path:
// holes describe empty background, never chroma-key pixels inside editable media.
internal static class ConfigurationInputRegion
{
    internal static Region Create(Size size, IReadOnlyList<ScreenOptions> screens,
        IReadOnlyDictionary<string, PointOptions> previews, string? selected, double hitPercent,
        float edgeRadius, Func<ScreenOptions, string?> caption, Size hint)
    {
        var result = new Region(); result.MakeEmpty();
        try
        {
            foreach (var screen in screens)
            {
                var shape = previews.TryGetValue(screen.Id, out var preview) ? preview : screen.Points;
                var outline = screen.IsLedArray ? LedGeometry.Band(shape, screen.Perspective!.Led!.SamplingThicknessPercent, size.Width, size.Height) : shape;
                using var path = new GraphicsPath(FillMode.Alternate);
                path.AddPolygon(outline.Vertices.Select(p => Pixel(p, size)).ToArray());
                if (screen.IsBackgroundMask)
                {
                    using var outside = new Region(new Rectangle(Point.Empty, size));
                    outside.Exclude(path); result.Union(outside);
                    if (screen.Id == selected) result.Union(path);
                    else continue; // Unselected background-mask guides are hidden and not mouse-selectable.
                }
                else result.Union(path);
                using (var border = (GraphicsPath)path.Clone())
                using (var pen = new Pen(Color.Black, Math.Max(2, edgeRadius * 2)) { LineJoin = LineJoin.Round })
                { border.Widen(pen); result.Union(border); }
                var radius = (float)Math.Max(PointEditing.HitRadius(size.Width, size.Height, hitPercent), 18);
                foreach (var point in shape.Vertices)
                {
                    var at = Pixel(point, size);
                    using var handle = new GraphicsPath(); handle.AddEllipse(at.X-radius, at.Y-radius, radius*2, radius*2); result.Union(handle);
                }
                if (screen.IsLed && !screen.IsLedArray)
                {
                    var at = Pixel(LedGeometry.RotationHandle(shape, size.Width, size.Height), size);
                    result.Union(new RectangleF(at.X-20, at.Y-20, 40, 40));
                }
                if (!screen.IsMat || screen.Id == selected)
                    result.Union(ScreenNameLabel.CaptionBounds(screen.Name+(screen.IsLocked ? " [LOCKED]" : ""), shape, size.Width, size.Height, caption(screen)));
            }
            if (!hint.IsEmpty) result.Union(new Rectangle((size.Width-hint.Width)/2, Math.Max(0,size.Height-hint.Height-18), hint.Width,hint.Height));
            result.Intersect(new Rectangle(Point.Empty, size));
            return result;
        }
        catch { result.Dispose(); throw; }
    }
    private static PointF Pixel(ScreenPoint point, Size size) => new((float)(point.X*(size.Width-1)),(float)(point.Y*(size.Height-1)));
}
