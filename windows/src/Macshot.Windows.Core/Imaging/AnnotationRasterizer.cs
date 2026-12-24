using Macshot.Windows.Core.Annotations;
using Macshot.Windows.Core.Capture;

namespace Macshot.Windows.Core.Imaging;

/// <summary>
/// Composites annotations onto a BGRA, top-down frame.
/// </summary>
/// <remarks>
/// This is the one draw path: the live preview and the delivered image both come
/// from here, so they cannot disagree. Tools that need font or emoji rendering
/// (text, number, stamp) carry their glyphs as an <see cref="AnnotationSprite"/>
/// the UI layer rasterized, which is what keeps them on this path instead of
/// growing a second one; see <c>docs/windows-port/architecture.md</c>, decisions D3
/// and D7.
/// </remarks>
public static class AnnotationRasterizer
{
    private const int EllipseMinimumSegments = 32;

    /// <summary>Samples per rounded corner, whatever the radius.</summary>
    private const int CornerMinimumSegments = 6;

    /// <summary>Extra margin around a stroke so its antialiased edge is not clipped.</summary>
    private const double AntialiasMargin = 2;

    /// <summary>How much of the highlighter's colour covers what is under it.</summary>
    private const double MarkerOpacity = 0.35;

    /// <summary>
    /// The tools this rasterizer draws, which is what the toolbar may offer. A tool
    /// outside this list reaches <see cref="DrawAnnotation"/>'s default case and
    /// throws, so building the toolbar from here is what stops the two drifting
    /// apart.
    /// </summary>
    public static IReadOnlyList<AnnotationTool> SupportedTools { get; } =
    [
        AnnotationTool.Arrow,
        AnnotationTool.Rectangle,
        AnnotationTool.Ellipse,
        AnnotationTool.Line,
        AnnotationTool.Pencil,
        AnnotationTool.Marker,
        AnnotationTool.Censor,
        AnnotationTool.Text,
        AnnotationTool.Number,
        AnnotationTool.Stamp,
        AnnotationTool.Measure,
        AnnotationTool.Loupe,
        AnnotationTool.Highlight,
    ];

    /// <summary>The bar across each end of a measure, in stroke widths.</summary>
    private const double MeasureCapLength = 3;

    /// <summary>
    /// Segments a bent line is flattened into. Enough that the curve reads as a curve
    /// at any size a capture is taken at, and cheap because each one is only a point.
    /// </summary>
    private const int BendSegments = 24;

    /// <summary>
    /// Segments one leg of a sketchy arrow's chevron is flattened into. Fewer than the
    /// shaft's, because a leg is a fraction of the shaft's length and the bow on it is a
    /// single arc rather than a wander.
    /// </summary>
    private const int ChevronSegments = 12;

    /// <summary>
    /// How many places a banner arrow's taper is measured at. Fewer than macshot's 64
    /// would show as flats down the side of a bent one; more buys nothing, because the
    /// centreline it samples is itself only <see cref="BendSegments"/> long.
    /// </summary>
    private const int BannerSamples = 64;

    public static byte[] Render(
        int width,
        int height,
        ReadOnlySpan<byte> bgraPixels,
        IEnumerable<Annotation> annotations)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);

        var output = new byte[checked(width * height * 4)];
        RenderInto(width, height, bgraPixels, output, annotations);
        return output;
    }

    /// <summary>
    /// Renders into a caller-owned buffer. The live preview redraws on every pointer
    /// move, and allocating a fresh multi-megabyte frame each time would put the
    /// whole capture under GC pressure for the length of a drag.
    /// </summary>
    public static void RenderInto(
        int width,
        int height,
        ReadOnlySpan<byte> bgraPixels,
        byte[] destination,
        IEnumerable<Annotation> annotations)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentNullException.ThrowIfNull(annotations);

        var expectedLength = checked(width * height * 4);
        if (bgraPixels.Length != expectedLength)
        {
            throw new ArgumentException("The pixel buffer does not match the frame dimensions.", nameof(bgraPixels));
        }

        if (destination.Length != expectedLength)
        {
            throw new ArgumentException(
                "The destination buffer does not match the frame dimensions.",
                nameof(destination));
        }

        bgraPixels.CopyTo(destination);

        // Walked more than once, so a lazy sequence is settled first. The preview hands in
        // a Select over the document on every pointer move; enumerating that twice would
        // rebuild every translated mark twice for the same frame.
        var marks = annotations as IReadOnlyList<Annotation> ?? [.. annotations];
        foreach (var mark in marks)
        {
            mark.Style.Validate();
        }

        // Region effects rewrite the pixels they cover, so they belong to the capture
        // rather than to what is drawn on it; the spotlight dims that capture; the marks
        // go on top of both. macshot's own order (OverlayView.swift:9481-9492), and the
        // reason for it is that a dim laid over the marks would darken the very things
        // that were drawn to be read.
        foreach (var mark in marks)
        {
            if (mark.IsRegionEffect)
            {
                DrawAnnotation(destination, width, height, mark);
            }
        }

        Spotlight(destination, width, height, marks);

        foreach (var mark in marks)
        {
            if (!mark.IsRegionEffect)
            {
                DrawAnnotation(destination, width, height, mark);
            }
        }
    }

    internal static void DrawAnnotation(byte[] pixels, int width, int height, Annotation annotation)
    {
        switch (annotation.Tool)
        {
        case AnnotationTool.Pencil:
            CompositeStrokes(pixels, width, height, [BuildFreeformPath(annotation)], annotation);
            break;
        case AnnotationTool.Line:
            CompositeStrokes(pixels, width, height, [BuildShaftPath(annotation)], annotation);
            break;
        case AnnotationTool.Marker:
            // macshot's highlighter (Annotation.swift:629-630, 666-797): through the
            // samples as the hand made them, six times the width the row shows, at a
            // fixed 0.35 whatever the colour's own alpha, and solid with no halo — the
            // marker never takes the line style the pencil does
            // (MarkerToolHandler.swift:53-59).
            CompositeStrokes(
                pixels,
                width,
                height,
                [BuildFreeformPath(annotation)],
                annotation with
                {
                    Style = annotation.Style with
                    {
                        StrokeWidth = annotation.InkWidth,
                        Color = annotation.Style.Color with { Alpha = byte.MaxValue },
                        Opacity = MarkerOpacity,
                        LineStyle = LineStyle.Solid,
                        Outline = null,
                    },
                });
            break;
        case AnnotationTool.Highlight:
            // Only the hairline: what makes a spotlight a spotlight is the dim outside it,
            // and that is one pass over every spotlight at once rather than anything this
            // mark draws for itself. See <see cref="Spotlight"/>.
            CompositeStrokes(
                pixels,
                width,
                height,
                [BuildRectanglePath(annotation.BoundingRect)],
                SpotlightBorder(annotation));
            break;
        case AnnotationTool.Arrow:
            CompositeArrow(pixels, width, height, annotation);
            break;
        case AnnotationTool.Measure:
            CompositeStrokes(pixels, width, height, BuildMeasurePaths(annotation), annotation);

            // The reading itself is glyphs, which Core cannot draw. It arrives as a
            // sprite the way text does, and is absent while the ruler is still being
            // dragged out, so this draws whatever is there.
            if (annotation.Sprite is not null)
            {
                CompositeSprite(pixels, width, height, annotation);
            }

            break;
        case AnnotationTool.Loupe:
            PixelEffects.Magnify(
                pixels,
                width,
                height,
                annotation.BoundingRect,
                annotation.Style.LoupeMagnification);
            CompositeStrokes(
                pixels,
                width,
                height,
                [BuildEllipsePath(annotation.BoundingRect)],
                annotation);
            break;
        case AnnotationTool.Rectangle:
            CompositeFillable(
                pixels,
                width,
                height,
                BuildRectanglePath(annotation.BoundingRect, annotation.Style.CornerRadius),
                annotation);
            break;
        case AnnotationTool.Ellipse:
            CompositeFillable(pixels, width, height, BuildEllipsePath(annotation.BoundingRect), annotation);
            break;
        case AnnotationTool.Censor:
            Censor(pixels, width, height, annotation);
            break;
        case AnnotationTool.Text:
        case AnnotationTool.Number:
        case AnnotationTool.Stamp:
            CompositeSprite(pixels, width, height, annotation);
            break;
        default:
            throw new NotSupportedException($"{annotation.Tool} is not yet rasterizable.");
        }
    }

    /// <summary>
    /// Draws a sprite one to one where the annotation puts it. Nothing is resampled:
    /// the sprite was rasterized at capture resolution, and scaling glyph pixels here
    /// would blur exactly the marks whose sharpness is the point.
    /// </summary>
    /// <remarks>
    /// <see cref="AnnotationStyle"/> plays no part. Colour, size, and opacity were
    /// chosen when the sprite was rasterized, so applying them again would apply them
    /// twice.
    /// </remarks>
    private static void CompositeSprite(byte[] pixels, int width, int height, Annotation annotation)
    {
        if (annotation.Sprite is not { } sprite)
        {
            // Fail loudly rather than skip: a sprite tool with no sprite is a bug in
            // whatever committed the annotation, and silently drawing nothing would
            // hand the user an export missing a mark they placed.
            throw new NotSupportedException(
                $"A {annotation.Tool} annotation carries no sprite. Sprites are produced by the UI "
                + "layer when the annotation is committed; see architecture decision D7.");
        }

        var origin = SpriteOrigin(annotation, sprite);
        var originX = (int)Math.Round(origin.X);
        var originY = (int)Math.Round(origin.Y);
        var source = sprite.Pixels;

        for (var row = 0; row < sprite.Height; row++)
        {
            var y = originY + row;
            if (y < 0 || y >= height)
            {
                continue;
            }

            for (var column = 0; column < sprite.Width; column++)
            {
                var x = originX + column;
                if (x < 0 || x >= width)
                {
                    continue;
                }

                var from = (row * sprite.Width + column) * 4;
                var alpha = source[from + 3];
                if (alpha == 0)
                {
                    // Glyph sprites are mostly empty, so this is the common case.
                    continue;
                }

                var to = (y * width + x) * 4;
                pixels[to] = OverPremultiplied(pixels[to], source[from], alpha);
                pixels[to + 1] = OverPremultiplied(pixels[to + 1], source[from + 1], alpha);
                pixels[to + 2] = OverPremultiplied(pixels[to + 2], source[from + 2], alpha);
                pixels[to + 3] = byte.MaxValue;
            }
        }
    }

    /// <summary>
    /// Where a sprite's top-left pixel lands.
    /// </summary>
    /// <remarks>
    /// The annotation's own top-left for the tools whose sprite <em>is</em> the mark — a
    /// label, a badge, a stamp are drawn where they were placed. A ruler is the exception:
    /// its mark is the line, and its sprite is a reading about that line, so it is set
    /// beside the span rather than on top of one end of it.
    /// </remarks>
    private static CapturePoint SpriteOrigin(Annotation annotation, AnnotationSprite sprite)
    {
        if (annotation.Tool != AnnotationTool.Measure)
        {
            var bounds = annotation.BoundingRect;
            return new CapturePoint(bounds.X, bounds.Y);
        }

        return MeasureReadingOrigin(annotation, sprite);
    }

    /// <summary>
    /// Centres the reading across the middle of the ruler and pushes it clear of the line,
    /// on the side a reader expects to find it: above a span that runs across, and to the
    /// right of one that runs down.
    /// </summary>
    private static CapturePoint MeasureReadingOrigin(Annotation annotation, AnnotationSprite sprite)
    {
        var path = MeasurePath(annotation);
        var length = PathLength(path);
        if (length <= 0)
        {
            return new CapturePoint(path[0].X - (sprite.Width / 2.0), path[0].Y - (sprite.Height / 2.0));
        }

        // Halfway along the line as drawn, not halfway between the ends: on a ruler bent
        // through anchors the two are nowhere near each other, and the reading has to sit
        // beside the line it describes.
        var mid = PointAlong(path, length / 2, out var heading);

        // Unit vector at right angles to the line there, flipped so it never points down: a
        // reading under the line would be read as belonging to whatever is below it.
        var acrossX = -heading.Y;
        var acrossY = heading.X;
        if (acrossY > 0 || (acrossY == 0 && acrossX < 0))
        {
            acrossX = -acrossX;
            acrossY = -acrossY;
        }

        // Far enough out that the end bars, which are as long as the stroke is wide, do
        // not run into the digits.
        var reach = Math.Max(annotation.Style.StrokeWidth * MeasureCapLength, 6 * annotation.Style.PixelsPerPoint) + (sprite.Height / 2.0);

        return new CapturePoint(
            mid.X + (acrossX * reach) - (sprite.Width / 2.0),
            mid.Y + (acrossY * reach) - (sprite.Height / 2.0));
    }

    /// <summary>
    /// Source-over for a premultiplied source: <c>dst = src + dst × (1 - a)</c>. The
    /// source colour is already scaled by its alpha, so it is added rather than
    /// interpolated; treating it as straight alpha would darken every glyph edge.
    /// </summary>
    private static byte OverPremultiplied(byte destination, byte source, byte sourceAlpha)
    {
        var kept = (destination * (byte.MaxValue - sourceAlpha) + byte.MaxValue / 2) / byte.MaxValue;
        return (byte)Math.Min(byte.MaxValue, source + kept);
    }

    /// <summary>
    /// The cell a pixelated region is averaged into, in frame pixels. Fixed, as it is on
    /// macOS: how much of a redaction survives is not a thing to leave to a slider that
    /// was set for something else, and a cell that changed with the stroke width would
    /// make the same redaction a different strength from one capture to the next.
    /// </summary>
    /// <remarks>
    /// macshot scales the region down by 8, then by 2 again, then blows it back up with
    /// nearest-neighbour sampling — sixteen source pixels to a cell, which is what this
    /// averages over directly.
    /// </remarks>
    private const double CensorBlock = 16;

    /// <summary>
    /// Blurs, solids, pixelates or fills in the region, by the mode the mark carries,
    /// turned with the mark when it has been turned.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The redaction tool is the one area shape whose mark is not a path, so it was the
    /// one the rotation handle moved without moving what was drawn: the grips and the
    /// outline swung round and the black box stayed square to the screen. A redaction
    /// laid over something at an angle — a signature, a name in a screenshot of a
    /// rotated card — could only be covered by a box big enough to cover its
    /// surroundings too.
    /// </para>
    /// <para>
    /// Everything but the solid fill rewrites the pixels it covers by walking the
    /// frame's own rows and columns, and none of them can be walked along a turned
    /// axis. So each runs over the upright rectangle the turned shape sits in and
    /// <see cref="CoverageMask.KeepInside"/> takes back the corners that were never
    /// inside it. A blur then samples a little of what is beside the shape, which the
    /// upright path is careful not to do — but what it pulls in is the unredacted
    /// surroundings the reader can already see, never the covered pixels, so it costs
    /// nothing the redaction was for.
    /// </para>
    /// </remarks>
    private static void Censor(byte[] pixels, int width, int height, Annotation annotation)
    {
        if (annotation.Rotation == 0)
        {
            CensorUpright(pixels, width, height, annotation, annotation.BoundingRect);
            return;
        }

        var quad = Oriented(annotation, [BuildRectanglePath(annotation.BoundingRect)])[0];
        if (!TryGetPathBounds([quad], out var swept))
        {
            return;
        }

        using var mask = CoverageMask.ForBounds(swept, 0, width, height);
        if (mask is null)
        {
            return;
        }

        mask.AddPolygon(quad);

        // The solid mode paints rather than rewrites, so it goes straight through the
        // mask: laying it over the whole rectangle first and taking the corners back
        // after would blend the colour twice at every fractional edge pixel.
        if (annotation.Style.CensorMode == CensorMode.Solid)
        {
            mask.Composite(pixels, width, annotation.Style.Color, annotation.Style.Opacity);
            return;
        }

        var before = mask.Snapshot(pixels, width);
        CensorUpright(pixels, width, height, annotation, mask.Bounds);
        mask.KeepInside(pixels, width, before);
    }

    private static void CensorUpright(
        byte[] pixels,
        int width,
        int height,
        Annotation annotation,
        CaptureRegion region)
    {
        switch (annotation.Style.CensorMode)
        {
        case CensorMode.Blur:
            PixelEffects.Blur(pixels, width, height, region, BlurRadius(region));
            break;
        case CensorMode.Solid:
            CompositeFill(pixels, width, height, region, annotation.Style);
            break;
        case CensorMode.Erase:
            PixelEffects.Erase(pixels, width, height, region);
            break;
        default:
            PixelEffects.Pixelate(pixels, width, height, region, CensorBlock);
            break;
        }
    }

    /// <summary>
    /// macshot's <c>max(10, min(width, height) × 0.03)</c>. It scales with the region
    /// rather than with a setting: a blur wide enough to hide a line of text in a small
    /// region is nothing at all across a whole window.
    /// </summary>
    private static double BlurRadius(CaptureRegion region) =>
        Math.Max(10, Math.Min(region.Width, region.Height) * 0.03);

    /// <summary>The hairline round a spotlight, in points — macshot's own 1.5.</summary>
    private const double SpotlightBorderWidth = 1.5;

    /// <summary>
    /// How solid that hairline is. macshot draws it white at 0.6, which is enough to find
    /// the edge of the light against a bright photograph and little enough that it does
    /// not become a rectangle in its own right.
    /// </summary>
    private const double SpotlightBorderOpacity = 0.6;

    private static readonly AnnotationColor SpotlightBorderColor = new(255, 255, 255);

    /// <summary>
    /// The style the ring round a spotlight is drawn in: white, thin, and the annotation's
    /// own dash pattern.
    /// </summary>
    /// <remarks>
    /// Fixed rather than taken from the drawing colour and the size slider, as macshot
    /// fixes it (<c>Annotation.swift:2058</c>). The mark here is the region left bright —
    /// a ring in the current colour at the current width would read as a rectangle
    /// somebody drew round it, and a ring the colour of what it sits on would vanish.
    /// </remarks>
    private static Annotation SpotlightBorder(Annotation annotation) => annotation with
    {
        Style = annotation.Style with
        {
            Color = SpotlightBorderColor,
            Opacity = SpotlightBorderOpacity,
            StrokeWidth = SpotlightBorderWidth * annotation.Style.PixelsPerPoint,

            // A halo would be a second ring round the first, in a colour the tool never
            // offered: the spotlight is not drawn in the style the halo belongs to.
            Outline = null,
        },
    };

    /// <summary>
    /// Takes down everything outside the spotlights, in one pass over the union of them.
    /// </summary>
    /// <remarks>
    /// <para>
    /// One pass rather than one per mark, which is what makes two overlapping spotlights
    /// read as one lit region instead of dimming their surroundings twice over. A pixel
    /// keeps the brightest claim any spotlight makes on it — the maximum, not the sum —
    /// which is the union macshot punches with <c>destinationOut</c> rather than the
    /// even-odd fill it warns against, where a point inside two rectangles would count as
    /// outside them (<c>Annotation.swift:2077-2080</c>).
    /// </para>
    /// <para>
    /// The whole set shares one strength, taken from the strongest spotlight, because the
    /// dim is a single layer over the capture and a layer has one opacity. Two strengths
    /// would need two layers, and the second would darken what the first already had.
    /// </para>
    /// </remarks>
    internal static void Spotlight(byte[] pixels, int width, int height, IReadOnlyList<Annotation> marks)
    {
        var lit = new List<CaptureRegion>();
        var strength = 0d;

        foreach (var mark in marks)
        {
            if (mark.Tool != AnnotationTool.Highlight)
            {
                continue;
            }

            strength = Math.Max(strength, mark.Style.DimOpacity);

            // A spotlight dragged out and abandoned is a couple of pixels across. Lighting
            // it would leave a speck of undimmed capture that cannot be aimed at to undo.
            var bounds = mark.BoundingRect.Intersect(new CaptureRegion(0, 0, width, height));
            if (bounds.Width > 1 && bounds.Height > 1)
            {
                lit.Add(bounds);
            }
        }

        if (lit.Count == 0 || strength <= 0)
        {
            return;
        }

        // Nearly every pixel is either lit or as dark as the dim goes, and what that does to
        // a channel is one of 256 answers.
        var dimmed = new byte[256];
        for (var value = 0; value < dimmed.Length; value++)
        {
            dimmed[value] = Darken((byte)value, strength);
        }

        RowBands.Run(height, width, (from, to) =>
        {
            var brightness = new double[width];
            for (var y = from; y < to; y++)
            {
                var row = pixels.AsSpan(y * width * 4, width * 4);
                Array.Clear(brightness);
                foreach (var region in lit)
                {
                    var down = Overlap(region.Y, region.Bottom, y);
                    if (down <= 0)
                    {
                        continue;
                    }

                    var last = Math.Min(width - 1, (int)Math.Ceiling(region.Right));
                    for (var x = (int)Math.Floor(region.X); x <= last; x++)
                    {
                        brightness[x] = Math.Max(brightness[x], down * Overlap(region.X, region.Right, x));
                    }
                }

                for (var x = 0; x < width; x++)
                {
                    var offset = x * 4;
                    if (brightness[x] <= 0)
                    {
                        row[offset] = dimmed[row[offset]];
                        row[offset + 1] = dimmed[row[offset + 1]];
                        row[offset + 2] = dimmed[row[offset + 2]];
                        continue;
                    }

                    var alpha = (1 - brightness[x]) * strength;
                    if (alpha <= 0)
                    {
                        continue;
                    }

                    row[offset] = Darken(row[offset], alpha);
                    row[offset + 1] = Darken(row[offset + 1], alpha);
                    row[offset + 2] = Darken(row[offset + 2], alpha);
                }
            }
        });
    }

    /// <summary>
    /// How much of the pixel at <paramref name="at"/> lies between the two edges, from
    /// none of it to all of it. Fractional so the edge of the light is not a staircase on
    /// a spotlight that was not dragged to a whole pixel.
    /// </summary>
    private static double Overlap(double from, double to, int at) =>
        Math.Clamp(Math.Min(to, at + 1) - Math.Max(from, at), 0, 1);

    /// <summary>
    /// Mixes one channel towards black. The alpha byte is left alone: the dim says how
    /// much light reaches the capture, not how much of the capture is there.
    /// </summary>
    private static byte Darken(byte channel, double alpha) =>
        (byte)Math.Clamp(Math.Round(channel * (1 - alpha)), byte.MinValue, byte.MaxValue);

    private static CapturePoint[] BuildFreeformPath(Annotation annotation)
    {
        return annotation.Points.Count > 0
            ? [.. annotation.Points]
            : [annotation.Start, annotation.End];
    }

    private static CapturePoint[] BuildRectanglePath(CaptureRegion bounds, double cornerRadius = 0)
    {
        var left = bounds.X;
        var top = bounds.Y;
        var right = bounds.X + bounds.Width;
        var bottom = bounds.Y + bounds.Height;

        // Never more than half the shorter side: a larger radius has no corner left to
        // round, and letting it grow past that would make the arcs cross and the shape
        // fold in on itself.
        var radius = Math.Min(cornerRadius, Math.Min(bounds.Width, bounds.Height) / 2);
        if (radius <= 0)
        {
            return
            [
                new CapturePoint(left, top),
                new CapturePoint(right, top),
                new CapturePoint(right, bottom),
                new CapturePoint(left, bottom),
                new CapturePoint(left, top),
            ];
        }

        // Sampled at roughly a point per pixel of arc, the way the ellipse is, so a
        // large corner does not come out as a visible chamfer.
        var perCorner = Math.Max(CornerMinimumSegments, (int)Math.Ceiling(radius));
        var path = new List<CapturePoint>((perCorner + 1) * 4 + 1);

        AddCorner(path, right - radius, bottom - radius, radius, 0, perCorner);
        AddCorner(path, left + radius, bottom - radius, radius, Math.PI / 2, perCorner);
        AddCorner(path, left + radius, top + radius, radius, Math.PI, perCorner);
        AddCorner(path, right - radius, top + radius, radius, 3 * Math.PI / 2, perCorner);
        path.Add(path[0]);

        return [.. path];
    }

    /// <summary>
    /// Adds a quarter circle about a corner's centre, starting at
    /// <paramref name="startAngle"/> and turning a quarter clockwise in frame space.
    /// </summary>
    private static void AddCorner(
        List<CapturePoint> path,
        double centerX,
        double centerY,
        double radius,
        double startAngle,
        int segments)
    {
        for (var segment = 0; segment <= segments; segment++)
        {
            var angle = startAngle + (Math.PI / 2 * segment / segments);
            path.Add(new CapturePoint(
                centerX + radius * Math.Cos(angle),
                centerY + radius * Math.Sin(angle)));
        }
    }

    private static CapturePoint[] BuildEllipsePath(CaptureRegion bounds)
    {
        var radiusX = bounds.Width / 2;
        var radiusY = bounds.Height / 2;
        var centerX = bounds.X + radiusX;
        var centerY = bounds.Y + radiusY;
        if (radiusX <= 0 || radiusY <= 0)
        {
            return
            [
                new CapturePoint(bounds.X, bounds.Y),
                new CapturePoint(bounds.X + bounds.Width, bounds.Y + bounds.Height),
            ];
        }

        var segments = Math.Max(EllipseMinimumSegments, (int)Math.Ceiling(Math.PI * (radiusX + radiusY)));
        var path = new CapturePoint[segments + 1];
        for (var segment = 0; segment <= segments; segment++)
        {
            var angle = 2 * Math.PI * segment / segments;
            path[segment] = new CapturePoint(
                centerX + radiusX * Math.Cos(angle),
                centerY + radiusY * Math.Sin(angle));
        }

        return path;
    }

    /// <summary>
    /// The path from one end of a line to the other: straight, bowed out to the side when
    /// the annotation carries a bend, or run through its anchors when it has been given
    /// them.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The one place a linear mark's centreline is built, which is why the head, the tail
    /// bar, the banner taper and the sketchy wobble all follow the anchors without knowing
    /// anything about them: each is derived from the path this returns.
    /// </para>
    /// <para>
    /// Anchors are tried before the bend, and the two never both apply — adding an anchor
    /// clears the bend (<see cref="Annotation.WithAnchorAt"/>), as macOS clears its
    /// <c>controlPoint</c>. A bend is a cubic with one control point given twice, which is
    /// exactly how macOS bows a line
    /// (<c>curve(to:controlPoint1:cp,controlPoint2:cp)</c>, <c>Annotation.swift:891</c>).
    /// Not the quadratic this drew before: the two reach different distances towards the
    /// same control, so a quadratic bowed by three quarters of what macshot's does.
    /// </para>
    /// </remarks>
    private static CapturePoint[] BuildShaftPath(Annotation annotation)
    {
        if (annotation.HasWaypoints)
        {
            return SmoothPath.Through(annotation.AnchorPath);
        }

        if (annotation.Bend == 0 && annotation.BendAlong == 0)
        {
            return [annotation.Start, annotation.End];
        }

        var control = BendControlPoint(annotation);
        var path = new CapturePoint[BendSegments + 1];
        for (var step = 0; step <= BendSegments; step++)
        {
            path[step] = CubicAt(annotation.Start, control, annotation.End, (double)step / BendSegments);
        }

        return path;
    }

    /// <summary>
    /// The single control point a bend describes: off the middle of the straight path, by
    /// the two bend fractions of that path's length — sideways, and along.
    /// </summary>
    /// <remarks>
    /// Both of the path's own vectors are exactly as long as the path is: the delta
    /// itself, and <c>(-deltaY, deltaX)</c> at right angles to it. So a bend fraction
    /// times either one is that fraction of the length in that direction, which is what
    /// makes a bow keep its shape when the mark is dragged longer.
    /// </remarks>
    private static CapturePoint BendControlPoint(Annotation annotation)
    {
        var deltaX = annotation.End.X - annotation.Start.X;
        var deltaY = annotation.End.Y - annotation.Start.Y;
        var along = 0.5 + annotation.BendAlong;

        return new CapturePoint(
            annotation.Start.X + (deltaX * along) - (deltaY * annotation.Bend),
            annotation.Start.Y + (deltaY * along) + (deltaX * annotation.Bend));
    }

    /// <summary>
    /// A cubic whose two controls are the same point, which collapses the usual four
    /// weights to three.
    /// </summary>
    private static CapturePoint CubicAt(CapturePoint start, CapturePoint control, CapturePoint end, double t)
    {
        var inverse = 1 - t;
        var a = inverse * inverse * inverse;
        var b = 3 * inverse * t;
        var c = t * t * t;

        return new CapturePoint(
            (a * start.X) + (b * control.X) + (c * end.X),
            (a * start.Y) + (b * control.Y) + (c * end.Y));
    }

    private static CapturePoint QuadraticAt(CapturePoint start, CapturePoint control, CapturePoint end, double t)
    {
        var inverse = 1 - t;
        var a = inverse * inverse;
        var b = 2 * inverse * t;
        var c = t * t;

        return new CapturePoint(
            (a * start.X) + (b * control.X) + (c * end.X),
            (a * start.Y) + (b * control.Y) + (c * end.Y));
    }

    /// <summary>
    /// The line a ruler measures along: straight between its ends, or through its anchors
    /// once it has been given them.
    /// </summary>
    /// <remarks>
    /// The bend is deliberately not honoured here, unlike <see cref="BuildShaftPath"/>: a
    /// ruler is offered no bend grip, so a non-zero one could only come from a hand-edited
    /// file, and drawing a bow the reading does not include would put a wrong number on
    /// the picture. This is also where the port goes past macOS — its <c>drawMeasure</c>
    /// (<c>Annotation.swift:1843</c>) draws start to end whatever the anchors say, while
    /// its hit test follows the curve, so a bent ruler there is grabbable along a path
    /// nothing drew. See <see cref="Annotation.Span"/>.
    /// </remarks>
    private static CapturePoint[] MeasurePath(Annotation annotation) => annotation.HasWaypoints
        ? SmoothPath.Through(annotation.AnchorPath)
        : [annotation.Start, annotation.End];

    /// <summary>
    /// A ruler: the line itself, with a bar square across each end so the exact pixel
    /// being measured from is unambiguous.
    /// </summary>
    private static IReadOnlyList<CapturePoint[]> BuildMeasurePaths(Annotation annotation)
    {
        var path = MeasurePath(annotation);

        // Square to the line where it leaves each end rather than to the chord between
        // them: on a ruler bent through anchors those are different directions, and a bar
        // square to the wrong one no longer marks the pixel it is measuring from. The
        // whole mark's direction stands in where the flattened curve doubles a sample, so
        // one degenerate piece cannot cost a bar the ruler plainly has a direction for.
        var chord = AcrossFrom(annotation.Start, annotation.End);
        if ((AcrossFrom(path[0], path[1]) ?? chord) is not { } atStart
            || (AcrossFrom(path[^2], path[^1]) ?? chord) is not { } atEnd)
        {
            return [path];
        }

        var reach = Math.Max(annotation.Style.StrokeWidth * MeasureCapLength, 6 * annotation.Style.PixelsPerPoint);
        return [path, Bar(path[0], atStart, reach), Bar(path[^1], atEnd, reach)];
    }

    /// <summary>
    /// The unit vector at right angles to <paramref name="from"/> → <paramref name="to"/>,
    /// or nothing at all when the two coincide and there is no direction to be square to.
    /// </summary>
    private static CapturePoint? AcrossFrom(CapturePoint from, CapturePoint to)
    {
        var deltaX = to.X - from.X;
        var deltaY = to.Y - from.Y;
        var length = Math.Sqrt((deltaX * deltaX) + (deltaY * deltaY));
        return length <= 0 ? null : new CapturePoint(-deltaY / length, deltaX / length);
    }

    private static CapturePoint[] Bar(CapturePoint at, CapturePoint across, double reach)
    {
        return
        [
            new CapturePoint(at.X - (across.X * reach), at.Y - (across.Y * reach)),
            new CapturePoint(at.X + (across.X * reach), at.Y + (across.Y * reach)),
        ];
    }

    /// <summary>
    /// The same paths turned about the centre of the annotation's upright bounding
    /// rectangle, which is the point the rotation handle swings around.
    /// </summary>
    private static IReadOnlyList<CapturePoint[]> Oriented(
        Annotation annotation,
        IReadOnlyList<CapturePoint[]> paths)
    {
        if (annotation.Rotation == 0)
        {
            return paths;
        }

        var bounds = annotation.BoundingRect;
        var centerX = bounds.X + (bounds.Width / 2);
        var centerY = bounds.Y + (bounds.Height / 2);
        var sin = Math.Sin(annotation.Rotation);
        var cos = Math.Cos(annotation.Rotation);

        var turned = new CapturePoint[paths.Count][];
        for (var index = 0; index < paths.Count; index++)
        {
            var path = paths[index];
            var rotated = new CapturePoint[path.Length];
            for (var step = 0; step < path.Length; step++)
            {
                var offsetX = path[step].X - centerX;
                var offsetY = path[step].Y - centerY;
                rotated[step] = new CapturePoint(
                    centerX + (offsetX * cos) - (offsetY * sin),
                    centerY + (offsetX * sin) + (offsetY * cos));
            }

            turned[index] = rotated;
        }

        return turned;
    }

    /// <summary>
    /// Draws an arrow: shaft and any bar as strokes, any head as a filled triangle,
    /// through one mask so the parts cannot show their seams through a translucent
    /// colour.
    /// </summary>
    private static void CompositeArrow(byte[] pixels, int width, int height, Annotation annotation)
    {
        var shaft = BuildShaftPath(annotation);
        var style = annotation.Style.ArrowStyle;

        // Which end the head is on. A double-headed arrow has one at each end, so
        // reversing it changes nothing — and the tail bar follows the head, or the arrow
        // would come out with a bar through its point.
        var pointing = !annotation.Style.ArrowReversed;

        // One solid shape rather than a shaft with something on the end, so it takes
        // neither a stroke nor a dash pattern. Its own branch for that reason.
        if (style == ArrowStyle.Banner)
        {
            CompositeShape(pixels, width, height, [], [BannerOutline(annotation, shaft, pointing)], annotation);
            return;
        }

        // Hand-drawn: every part of it is a wobble off the straight answer, so it shares
        // no geometry with the arrows above. Its own branch for the reason the banner has
        // one, and it drops the dash pattern for the same reason — a hand-drawn dashed
        // line reads as a mistake rather than as a style.
        if (style == ArrowStyle.Sketchy)
        {
            CompositeShape(
                pixels,
                width,
                height,
                SketchyArrow(annotation, shaft, pointing),
                [],
                annotation with { Style = annotation.Style with { LineStyle = LineStyle.Solid } });
            return;
        }

        var strokes = new List<CapturePoint[]> { shaft };
        var fills = new List<CapturePoint[]>();

        if (style == ArrowStyle.Open)
        {
            // Drawn rather than solid: the two sides of the same triangle, left open.
            var head = ArrowHead(annotation, shaft, atEnd: pointing);
            strokes.Add([head[0], head[1]]);
            strokes.Add([head[0], head[2]]);
        }
        else
        {
            fills.Add(ArrowHead(annotation, shaft, atEnd: pointing));
        }

        if (style == ArrowStyle.Double)
        {
            fills.Add(ArrowHead(annotation, shaft, atEnd: !pointing));
        }
        else if (style == ArrowStyle.Tail)
        {
            strokes.Add(TailBar(annotation, shaft));
        }

        CompositeShape(pixels, width, height, strokes, fills, annotation);
    }

    /// <summary>
    /// The outline of a banner arrow, walked up one side and back down the other.
    /// </summary>
    /// <remarks>
    /// <para>
    /// macshot's <c>drawThickArrow</c> (<c>Annotation.swift:1073</c>): a shaft that
    /// widens from a narrow tail into the base of a broad head, then the head itself.
    /// One closed polygon rather than a stroke, which is why a banner arrow ignores the
    /// dash pattern — there is no line on it to break up.
    /// </para>
    /// <para>
    /// Every size is scaled down together on a short arrow. Left alone, a heavy stroke
    /// dragged out two hundredths of the way across the screen gives a head wider than
    /// the arrow is long, which reads as a blot rather than as pointing at anything.
    /// </para>
    /// <para>
    /// macshot rounds the corners where the head meets the shaft. That is left square
    /// here: at the sizes this is drawn the rounding is under a pixel across, and the
    /// arcs would have to be sampled into the polygon this returns.
    /// </para>
    /// </remarks>
    private static CapturePoint[] BannerOutline(Annotation annotation, CapturePoint[] shaft, bool pointing)
    {
        var centre = pointing ? shaft : [.. shaft.Reverse()];
        var length = PathLength(centre);
        if (length <= 1)
        {
            return [];
        }

        var stroke = annotation.Style.StrokeWidth;
        var point = annotation.Style.PixelsPerPoint;
        var tailHalf = Math.Max(2 * point, stroke * 0.5);
        var shaftHalf = Math.Max(4 * point, stroke * 1.5);
        var headHalf = shaftHalf * 2;

        // The full width of the head against the arrow's length, with half again of
        // room, is what decides whether everything shrinks — macshot's own ratio.
        var fit = Math.Min(1, length / Math.Max(1, headHalf * 2 * 1.5));
        tailHalf *= fit;
        shaftHalf *= fit;
        headHalf *= fit;

        var headLength = Math.Min(length * 0.35, headHalf * 1.8);
        var tip = centre[^1];

        // Where the head starts, measured back along the centreline rather than along
        // the straight line to the tip: on a bent arrow those are different points, and
        // the straight one puts the head's base off the shaft.
        var baseAt = PointAlong(centre, length - headLength, out var heading);

        var left = new List<CapturePoint>();
        var right = new List<CapturePoint>();

        for (var step = 0; step <= BannerSamples; step++)
        {
            var t = (double)step / BannerSamples;
            var at = PointAlong(centre, (length - headLength) * t, out var along);
            var half = tailHalf + ((shaftHalf - tailHalf) * t);

            left.Add(new CapturePoint(at.X - (along.Y * half), at.Y + (along.X * half)));
            right.Add(new CapturePoint(at.X + (along.Y * half), at.Y - (along.X * half)));
        }

        // Up the left side, out to the head's left wing, round the tip, and back.
        right.Reverse();
        return
        [
            .. left,
            new CapturePoint(baseAt.X - (heading.Y * headHalf), baseAt.Y + (heading.X * headHalf)),
            tip,
            new CapturePoint(baseAt.X + (heading.Y * headHalf), baseAt.Y - (heading.X * headHalf)),
            .. right,
        ];
    }

    /// <summary>
    /// A hand-drawn arrow: a shaft that wanders off the line it was aimed along, under an
    /// open chevron whose two legs do not match.
    /// </summary>
    /// <remarks>
    /// <para>
    /// macshot's <c>drawSketchyArrow</c> (<c>Annotation.swift:1231</c>). Everything that
    /// makes it look drawn rather than laid down is asymmetry — the legs differ in length,
    /// in spread, in tilt and in which way they bow, and the nose overshoots the shaft the
    /// way a pen flick does. A version that varied only the shaft would read as a wobbly
    /// machine arrow, which is worse than a straight one.
    /// </para>
    /// <para>
    /// The shaft stops short of the head rather than running into it. A chevron is drawn
    /// over the end of a line by hand, not welded to it, and the small gap is most of what
    /// sells the whole mark.
    /// </para>
    /// <para>
    /// Returned as paths rather than composited here so the halo, the dash rules and the
    /// single-mask compositing all stay in <see cref="CompositeShape"/>: laid separately,
    /// the legs would blend twice against the shaft through a translucent colour.
    /// </para>
    /// </remarks>
    private static IReadOnlyList<CapturePoint[]> SketchyArrow(
        Annotation annotation,
        CapturePoint[] shaft,
        bool pointing)
    {
        var centre = pointing ? shaft : [.. shaft.Reverse()];
        var length = PathLength(centre);
        if (length <= 4)
        {
            return [centre];
        }

        var noise = new SketchyNoise(annotation.Id);
        var point = annotation.Style.PixelsPerPoint;
        var stroke = Math.Max(1.2 * point, annotation.Style.StrokeWidth);
        var headLength = Math.Min(Math.Max(stroke * 4.3, 13 * point), length * 0.27);
        var gap = Math.Clamp(stroke * 0.28, 1.5 * point, Math.Max(2 * point, length * 0.025));
        var shaftLength = Math.Max(0, length - headLength - gap);

        // How far off the line the shaft strays. Bounded at both ends: proportional
        // wobble on a heavy stroke would come out as a corkscrew, and none at all on a
        // hairline would leave a straight arrow wearing a crooked head.
        var wander = Math.Clamp(stroke * 0.18, 0.45 * point, 1.8 * point);
        var slowPhase = noise.Next(0, Math.Tau);
        var fastPhase = noise.Next(0, Math.Tau);

        // One sample per six pixels, floored so a short arrow still curves and capped so
        // a full-width one does not stamp a thousand discs for a wobble nobody can see.
        var steps = Math.Clamp((int)(length / 6), 12, 140);

        var wobbled = new CapturePoint[steps + 1];
        for (var step = 0; step <= steps; step++)
        {
            var progress = (double)step / steps;
            var at = PointAlong(centre, shaftLength * progress, out var along);

            // Died away at both ends, so the arrow still starts where the hand pressed
            // and still lines up with the head it is about to meet.
            var taper = Math.Pow(Math.Sin(progress * Math.PI), 0.85);
            var offset = ((Math.Sin((progress * 8.5) + slowPhase) * wander)
                + (Math.Sin((progress * 19) + fastPhase) * wander * 0.24)) * taper;

            wobbled[step] = new CapturePoint(
                at.X - (along.Y * offset),
                at.Y + (along.X * offset));
        }

        PointAlong(centre, length, out var heading);
        var tip = centre[^1];

        // The nose runs past where the drag stopped and a little to one side of it.
        var overshoot = noise.Next(headLength * 0.04, headLength * 0.14);
        var sideways = noise.Next(-headLength * 0.05, headLength * 0.05);
        var nose = new CapturePoint(
            tip.X + (heading.X * overshoot) - (heading.Y * sideways),
            tip.Y + (heading.Y * overshoot) + (heading.X * sideways));

        var spread = Math.Max(stroke * 2.6, 8 * point);

        // The legs are drawn one after the other from the same noise, which is what makes
        // them differ: passed by value each would start from the same state and the head
        // would come out symmetrical.
        var longLeg = headLength * noise.Next(0.92, 1.18);
        var longSpread = spread * noise.Next(0.95, 1.25);
        var shortLeg = headLength * noise.Next(0.78, 1.08);
        var shortSpread = spread * noise.Next(0.85, 1.15);

        return
        [
            wobbled,
            ChevronLeg(nose, heading, longLeg, longSpread, ref noise),
            ChevronLeg(nose, heading, shortLeg, -shortSpread, ref noise),
        ];
    }

    /// <summary>
    /// One leg of a hand-drawn chevron: back from the nose, out to the side by
    /// <paramref name="spread"/> — signed, so the two legs go opposite ways — and bowed.
    /// </summary>
    private static CapturePoint[] ChevronLeg(
        CapturePoint nose,
        CapturePoint heading,
        double legLength,
        double spread,
        ref SketchyNoise noise)
    {
        // A tilt off the perfect mirror, so the two legs are not the same leg reflected.
        var skew = noise.Next(-0.18, 0.18);
        var end = new CapturePoint(
            nose.X - (heading.X * legLength) - (heading.Y * spread) + (heading.X * skew * spread),
            nose.Y - (heading.Y * legLength) + (heading.X * spread) + (heading.Y * skew * spread));

        // Which way it bows is decided per leg. Mirrored, the head would read as a drawn
        // shape rather than as two strokes made one after the other.
        var bow = noise.Next(0.10, 0.22) * legLength * (noise.Coin() ? 1 : -1);

        // Off the midpoint, so the curve peaks where a stroke made in one movement does.
        var peak = noise.Next(0.40, 0.62);
        var drift = noise.Next(-0.08, 0.08) * legLength;

        var control = new CapturePoint(
            nose.X + ((end.X - nose.X) * peak) - (heading.Y * bow) + (heading.X * drift),
            nose.Y + ((end.Y - nose.Y) * peak) + (heading.X * bow) + (heading.Y * drift));

        var leg = new CapturePoint[ChevronSegments + 1];
        for (var step = 0; step <= ChevronSegments; step++)
        {
            leg[step] = QuadraticAt(nose, control, end, (double)step / ChevronSegments);
        }

        return leg;
    }

    /// <summary>
    /// The same wobble every time, for one arrow.
    /// </summary>
    /// <remarks>
    /// <para>
    /// macshot's <c>SketchyRNG</c> — xorshift32, seeded per annotation. A shared
    /// <see cref="Random"/> would reshuffle the arrow on every render, and the preview
    /// redraws on each pointer move: the arrow would boil for the whole length of a drag
    /// and come out of the export as a third shape again.
    /// </para>
    /// <para>
    /// Seeded from the annotation's own id rather than from a stored number, so the wobble
    /// survives a <c>with</c> expression, a reopened file, and a copy — all of which keep
    /// the id — without another field to remember in three places.
    /// </para>
    /// </remarks>
    private struct SketchyNoise(Guid seed)
    {
        // Never zero: xorshift is stuck at zero forever, and Guid.Empty is a real value
        // an annotation built by hand in a test can carry.
        private uint _state = (uint)seed.GetHashCode() | 1u;

        public double Next(double from, double to) =>
            from + ((double)Step() / uint.MaxValue * (to - from));

        public bool Coin() => (Step() & 1) == 0;

        private uint Step()
        {
            _state ^= _state << 13;
            _state ^= _state >> 17;
            _state ^= _state << 5;
            return _state;
        }
    }

    /// <summary>How far it is from one end of a polyline to the other.</summary>
    private static double PathLength(CapturePoint[] path)
    {
        var total = 0.0;
        for (var step = 1; step < path.Length; step++)
        {
            total += Distance(path[step - 1], path[step]);
        }

        return total;
    }

    /// <summary>
    /// The point a given distance along a polyline, and the unit direction there.
    /// </summary>
    /// <remarks>
    /// Clamped at both ends rather than extrapolated. A caller asking past the end wants
    /// the end, and a straight arrow's polyline is two points, where anything else would
    /// be answering about a line that is not there.
    /// </remarks>
    private static CapturePoint PointAlong(CapturePoint[] path, double distance, out CapturePoint direction)
    {
        direction = new CapturePoint(1, 0);
        if (path.Length < 2)
        {
            return path.Length == 1 ? path[0] : new CapturePoint(0, 0);
        }

        var travelled = 0.0;
        for (var step = 1; step < path.Length; step++)
        {
            var from = path[step - 1];
            var to = path[step];
            var span = Distance(from, to);
            if (span <= 0)
            {
                continue;
            }

            direction = new CapturePoint((to.X - from.X) / span, (to.Y - from.Y) / span);

            if (travelled + span >= distance)
            {
                var into = Math.Clamp(distance - travelled, 0, span);
                return new CapturePoint(from.X + (direction.X * into), from.Y + (direction.Y * into));
            }

            travelled += span;
        }

        return path[^1];
    }

    private static double Distance(CapturePoint from, CapturePoint to) =>
        Math.Sqrt(((to.X - from.X) * (to.X - from.X)) + ((to.Y - from.Y) * (to.Y - from.Y)));

    /// <summary>
    /// The triangle at one end of an arrow, tip first.
    /// </summary>
    /// <remarks>
    /// The direction is taken from the tangent where the shaft arrives rather than from
    /// the straight line between the ends, so a bent arrow's head still points along the
    /// curve.
    /// </remarks>
    private static CapturePoint[] ArrowHead(Annotation annotation, CapturePoint[] shaft, bool atEnd)
    {
        var tip = atEnd ? annotation.End : annotation.Start;
        var approach = shaft.Length >= 2
            ? (atEnd ? shaft[^2] : shaft[1])
            : (atEnd ? annotation.Start : annotation.End);

        var angle = Math.Atan2(tip.Y - approach.Y, tip.X - approach.X);
        var headLength = ArrowHeadLength(annotation.Style);

        return
        [
            tip,
            new CapturePoint(
                tip.X - headLength * Math.Cos(angle - Math.PI / 6),
                tip.Y - headLength * Math.Sin(angle - Math.PI / 6)),
            new CapturePoint(
                tip.X - headLength * Math.Cos(angle + Math.PI / 6),
                tip.Y - headLength * Math.Sin(angle + Math.PI / 6)),
        ];
    }

    /// <summary>
    /// The bar across the near end of a tailed arrow, square to the shaft where it
    /// leaves, so the arrow says where it starts as well as where it points.
    /// </summary>
    private static CapturePoint[] TailBar(Annotation annotation, CapturePoint[] shaft)
    {
        // The end the head is not on: a reversed arrow has its point at the start, so
        // the bar has to move to the other end or it would sit across the point.
        var reversed = annotation.Style.ArrowReversed;
        var root = reversed ? annotation.End : annotation.Start;
        var leaving = shaft.Length >= 2 ? (reversed ? shaft[^2] : shaft[1]) : (reversed ? annotation.Start : annotation.End);
        var angle = Math.Atan2(leaving.Y - root.Y, leaving.X - root.X) + (Math.PI / 2);

        // Half a head's length either side: wide enough to read as a deliberate end,
        // narrow enough that it cannot be mistaken for a head of its own.
        var reach = ArrowHeadLength(annotation.Style) / 2;

        return
        [
            new CapturePoint(root.X - reach * Math.Cos(angle), root.Y - reach * Math.Sin(angle)),
            new CapturePoint(root.X + reach * Math.Cos(angle), root.Y + reach * Math.Sin(angle)),
        ];
    }

    /// <summary>
    /// How far a head reaches back from its tip. Grows with the stroke, with a floor so
    /// a hairline arrow still ends in something visible.
    /// </summary>
    private static double ArrowHeadLength(AnnotationStyle style) =>
        Math.Max(style.StrokeWidth * 4, 10 * style.PixelsPerPoint);

    private static void CompositeStrokes(
        byte[] pixels,
        int width,
        int height,
        IReadOnlyList<CapturePoint[]> paths,
        Annotation annotation) =>
        CompositeShape(pixels, width, height, paths, [], annotation);

    /// <summary>
    /// Draws a closed shape the way its <see cref="ShapeFill"/> asks for.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Two composites for the middle mode rather than one, because a mask is composited at
    /// a single opacity and macshot's wash is half the alpha of the line over it. One pass
    /// would give a line as pale as its fill or a fill as solid as its line.
    /// </para>
    /// <para>
    /// The halo of a solid shape is stroked in a pass of its own for the matching reason:
    /// <see cref="CompositeShape"/> lays the halo through the same geometry it lays the
    /// mark through, and a polygon added to that mask lands exactly under the fill and is
    /// never seen. macshot strokes it at <c>strokeWidth + 6</c> around the shape
    /// (<c>Annotation.swift:1456</c>), which is a ring, so that is what is drawn.
    /// </para>
    /// </remarks>
    private static void CompositeFillable(
        byte[] pixels,
        int width,
        int height,
        CapturePoint[] path,
        Annotation annotation)
    {
        var style = annotation.Style;

        switch (style.ShapeFill)
        {
        case ShapeFill.Stroke:
            CompositeStrokes(pixels, width, height, [path], annotation);
            return;

        case ShapeFill.StrokeAndFill:
            CompositeShape(
                pixels,
                width,
                height,
                [],
                [path],
                annotation with
                {
                    Style = style with
                    {
                        Opacity = style.Opacity * AnnotationStyle.WashAlpha,

                        // The halo belongs to the line, and the line is the pass below.
                        // Laid here as well it would be drawn twice, and the overlap of a
                        // translucent halo with itself is a darker ring.
                        Outline = null,
                    },
                });

            CompositeStrokes(pixels, width, height, [path], annotation);
            return;

        default:
            if (style.Outline is { } halo)
            {
                CompositeStrokes(
                    pixels,
                    width,
                    height,
                    [path],
                    annotation with
                    {
                        Style = style with
                        {
                            Color = halo,
                            StrokeWidth = style.StrokeWidth + (AnnotationStyle.OutlineSpread * style.PixelsPerPoint),

                            // Solid whatever the shape's own pattern is, as macshot forces.
                            LineStyle = LineStyle.Solid,
                            Outline = null,
                        },
                    });
            }

            CompositeShape(
                pixels,
                width,
                height,
                [],
                [path],
                annotation with { Style = style with { Outline = null } });
            return;
        }
    }

    /// <summary>
    /// Draws a mark made of stroked paths, filled polygons, or both.
    /// </summary>
    /// <remarks>
    /// One mask for all of it. Compositing the strokes and then the fills would blend
    /// their overlap twice, which a solid colour hides and a translucent one shows as a
    /// darker seam where an arrow's head meets its shaft.
    /// </remarks>
    private static void CompositeShape(
        byte[] pixels,
        int width,
        int height,
        IReadOnlyList<CapturePoint[]> paths,
        IReadOnlyList<CapturePoint[]> fills,
        Annotation annotation)
    {
        var style = annotation.Style;
        paths = Oriented(annotation, paths);
        fills = Oriented(annotation, fills);

        // Bounds come from the built geometry, not from the annotation's start and
        // end points: an arrow head reaches outside the shaft's bounding box, and a
        // rotated shape outside its upright one.
        if (!TryGetPathBounds([.. paths, .. fills], out var bounds))
        {
            return;
        }

        // The halo first, and in a pass of its own: one mask can only be composited in
        // one colour, and the halo is by definition a different one.
        if (style.Outline is { } halo)
        {
            Lay(
                style with
                {
                    Color = halo,
                    StrokeWidth = style.StrokeWidth + (AnnotationStyle.OutlineSpread * style.PixelsPerPoint),

                    // Solid whatever the mark is, as macshot forces: a dashed halo round a
                    // dashed line is two rows of dots and reads as neither.
                    LineStyle = LineStyle.Solid,
                });
        }

        Lay(style);

        void Lay(AnnotationStyle laid)
        {
            using var mask = CoverageMask.ForBounds(
                bounds,
                (laid.StrokeWidth / 2) + AntialiasMargin,
                width,
                height);

            if (mask is null)
            {
                return;
            }

            foreach (var path in paths)
            {
                // Pressure applies to the path it was sampled along and to no other, so
                // the test is the count rather than a flag. The halo pass gets the same
                // paths, and so tapers with the mark instead of ringing a thinned stroke
                // with a stroke of full width.
                StrokePath(
                    mask,
                    path,
                    laid,
                    annotation.Pressures.Count == path.Length ? annotation.Pressures : null);
            }

            foreach (var fill in fills)
            {
                mask.AddPolygon(fill);
            }

            mask.Composite(pixels, width, laid.Color, laid.Opacity);
        }
    }

    private static void CompositeFill(
        byte[] pixels,
        int width,
        int height,
        CaptureRegion bounds,
        AnnotationStyle style)
    {
        using var mask = CoverageMask.ForBounds(bounds, 1, width, height);
        if (mask is null)
        {
            return;
        }

        mask.AddRectangle(bounds);
        mask.Composite(pixels, width, style.Color, style.Opacity);
    }

    /// <param name="pressures">
    /// One weight per point, or null for an even stroke. Ignored for a dashed or dotted
    /// line, as macshot ignores it (<c>Annotation.swift:728</c>): a dash is already a
    /// width that starts and stops, and varying it as well leaves a row of unrelated
    /// blobs.
    /// </param>
    private static void StrokePath(
        CoverageMask mask,
        CapturePoint[] path,
        AnnotationStyle style,
        IReadOnlyList<double>? pressures = null)
    {
        if (path.Length == 0)
        {
            return;
        }

        var polyline = new Polyline(path, style.LineStyle == LineStyle.Solid ? pressures : null);
        var radius = Math.Max(0.5, style.StrokeWidth / 2);

        // Half a radius between stamps keeps the stroke gap-free without stamping
        // far more discs than the stroke width warrants.
        var step = Math.Clamp(radius / 2, 0.25, 1);
        var total = polyline.Length;
        if (total <= 0)
        {
            mask.AddDisc(path[0].X, path[0].Y, radius);
            return;
        }

        var pattern = style.LineStyle.CreateDashPattern(style.StrokeWidth, style.PixelsPerPoint);
        if (pattern.Count == 0 || pattern.Sum() <= 0)
        {
            StampRange(mask, polyline, 0, total, radius, step);
            return;
        }

        var cursor = 0d;
        var index = 0;
        var inked = true;
        while (cursor < total)
        {
            var run = pattern[index];
            if (inked)
            {
                if (run <= 0)
                {
                    // A zero length "on" run is exactly how the dotted style is
                    // expressed: it must still deposit one round cap. Treating it as
                    // an empty range is what made dotted strokes render as nothing.
                    var dot = polyline.PointAt(cursor);
                    mask.AddDisc(dot.X, dot.Y, radius);
                }
                else
                {
                    StampRange(mask, polyline, cursor, Math.Min(cursor + run, total), radius, step);
                }
            }

            cursor += run;
            index = (index + 1) % pattern.Count;
            inked = !inked;
        }
    }

    private static void StampRange(
        CoverageMask mask,
        Polyline polyline,
        double from,
        double to,
        double radius,
        double step)
    {
        for (var distance = from; distance < to; distance += step)
        {
            var point = polyline.PointAt(distance);
            mask.AddDisc(point.X, point.Y, radius * polyline.WidthAt(distance));
        }

        var end = polyline.PointAt(to);
        mask.AddDisc(end.X, end.Y, radius * polyline.WidthAt(to));
    }

    private static bool TryGetPathBounds(IReadOnlyList<CapturePoint[]> paths, out CaptureRegion bounds)
    {
        var minX = double.MaxValue;
        var maxX = double.MinValue;
        var minY = double.MaxValue;
        var maxY = double.MinValue;
        var found = false;

        foreach (var path in paths)
        {
            foreach (var point in path)
            {
                minX = Math.Min(minX, point.X);
                maxX = Math.Max(maxX, point.X);
                minY = Math.Min(minY, point.Y);
                maxY = Math.Max(maxY, point.Y);
                found = true;
            }
        }

        bounds = found ? CaptureRegion.FromPoints(minX, minY, maxX, maxY) : default;
        return found;
    }

    /// <summary>A polyline that can be sampled by arc length, which is what dashing needs.</summary>
    private sealed class Polyline
    {
        /// <summary>
        /// The smallest share of the stroke width the lightest touch still draws —
        /// macshot's <c>minFraction</c>. A pen barely touching the glass has to leave a
        /// mark, or the start of every stroke goes missing.
        /// </summary>
        private const double MinPressureWidth = 0.2;

        /// <summary>
        /// The curve raw pressure is bent through. Under one, so the difference between a
        /// light and a medium touch is small and a deliberate press stands out —
        /// otherwise a stroke drawn at a comfortable weight reads as half-hearted.
        /// </summary>
        private const double PressureCurve = 0.6;

        private readonly CapturePoint[] _points;
        private readonly double[] _cumulative;
        private readonly IReadOnlyList<double>? _pressures;

        internal Polyline(CapturePoint[] points, IReadOnlyList<double>? pressures = null)
        {
            _points = points;
            _pressures = pressures?.Count == points.Length ? pressures : null;
            _cumulative = new double[points.Length];
            for (var index = 1; index < points.Length; index++)
            {
                var deltaX = points[index].X - points[index - 1].X;
                var deltaY = points[index].Y - points[index - 1].Y;
                _cumulative[index] = _cumulative[index - 1] + Math.Sqrt(deltaX * deltaX + deltaY * deltaY);
            }
        }

        internal double Length => _cumulative.Length == 0 ? 0 : _cumulative[^1];

        /// <summary>
        /// What share of the full stroke width to lay down at this distance, from
        /// <see cref="MinPressureWidth"/> to 1. Always 1 for a stroke drawn without
        /// pressure, so the caller has nothing to branch on.
        /// </summary>
        /// <remarks>
        /// Interpolated between the two samples either side rather than stepped at each
        /// one. A pen reports pressure at whatever rate the digitizer runs, and stepping
        /// would show those samples as visible collars along the stroke.
        /// </remarks>
        internal double WidthAt(double distance)
        {
            if (_pressures is null)
            {
                return 1;
            }

            return MinPressureWidth
                + (Math.Pow(Math.Clamp(SampleAt(distance), 0, 1), PressureCurve) * (1 - MinPressureWidth));
        }

        internal CapturePoint PointAt(double distance)
        {
            if (_points.Length == 1 || distance <= 0)
            {
                return _points[0];
            }

            if (distance >= Length)
            {
                return _points[^1];
            }

            var segment = Array.BinarySearch(_cumulative, distance);
            if (segment < 0)
            {
                segment = ~segment;
            }

            segment = Math.Clamp(segment, 1, _points.Length - 1);
            var segmentLength = _cumulative[segment] - _cumulative[segment - 1];
            if (segmentLength <= 0)
            {
                return _points[segment];
            }

            var progress = (distance - _cumulative[segment - 1]) / segmentLength;
            var start = _points[segment - 1];
            var end = _points[segment];
            return new CapturePoint(
                start.X + (end.X - start.X) * progress,
                start.Y + (end.Y - start.Y) * progress);
        }

        /// <summary>The pressure a given distance along, blended across the segment it falls in.</summary>
        private double SampleAt(double distance)
        {
            var pressures = _pressures!;
            if (pressures.Count == 1 || distance <= 0)
            {
                return pressures[0];
            }

            if (distance >= Length)
            {
                return pressures[^1];
            }

            var segment = Array.BinarySearch(_cumulative, distance);
            if (segment < 0)
            {
                segment = ~segment;
            }

            segment = Math.Clamp(segment, 1, pressures.Count - 1);
            var segmentLength = _cumulative[segment] - _cumulative[segment - 1];
            if (segmentLength <= 0)
            {
                return pressures[segment];
            }

            var progress = (distance - _cumulative[segment - 1]) / segmentLength;
            return pressures[segment - 1] + ((pressures[segment] - pressures[segment - 1]) * progress);
        }
    }
}
