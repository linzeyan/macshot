using System.Numerics;
using System.Runtime.InteropServices;
using Macshot.Windows.Core.Annotations;
using Macshot.Windows.Core.Capture;

namespace Macshot.Windows.Core.Imaging;

/// <summary>
/// Per-pixel coverage for one annotation, sized to that annotation's bounds.
/// </summary>
/// <remarks>
/// Strokes are built by stamping overlapping round caps. Blending each stamp
/// straight into the frame would blend the overlaps twice, so a translucent
/// marker stroke would come out mottled and a dashed stroke would darken at its
/// joints. Accumulating coverage first and compositing once reproduces how
/// <c>NSBezierPath</c> stroking behaves on macOS, and the fractional coverage at
/// the stamp edge gives antialiasing for free.
/// </remarks>
internal sealed class CoverageMask : IDisposable
{
    /// <summary>
    /// The coverage the last mask on this thread was done with, all of it back at zero. A
    /// drag makes one the size of the mark on every pointer move, which across a 4K capture
    /// is 26MB a move. Held weakly, so the collection macshot takes as it goes idle takes
    /// this as well.
    /// </summary>
    [ThreadStatic]
    private static WeakReference<float[]>? _spare;

    /// <summary>At least as long as the mask, and zero beyond it.</summary>
    private readonly float[] _coverage;

    /// <summary>
    /// The columns each row has been written in, and one run of columns in it known to be
    /// fully covered. The first is what lets a thin mark across a large frame be composited
    /// without reading its whole bounding box; the second is what lets the next stamp of a
    /// wide stroke touch only the pixels the last one did not already fill.
    /// </summary>
    private readonly Row[] _rows;

    private CoverageMask(int left, int top, int width, int height)
    {
        Left = left;
        Top = top;
        Width = width;
        Height = height;
        _coverage = Take(checked(width * height));
        _rows = new Row[height];
        Array.Fill(_rows, new Row { First = width, Last = -1 });
    }

    private static float[] Take(int length)
    {
        if (_spare is { } spare && spare.TryGetTarget(out var coverage) && coverage.Length >= length)
        {
            // Two masks at once would otherwise be drawing in the same one.
            _spare = null;
            return coverage;
        }

        // Rounded up, or a shape being dragged larger would need a new one every move.
        return new float[Math.Max(length, (int)Math.Min(BitOperations.RoundUpToPowerOf2((uint)length), Array.MaxLength))];
    }

    public void Dispose()
    {
        for (var row = 0; row < Height; row++)
        {
            var (first, last) = (_rows[row].First, _rows[row].Last);
            if (last >= first)
            {
                Array.Clear(_coverage, (row * Width) + first, last - first + 1);
                _rows[row] = new Row { First = Width, Last = -1 };
            }
        }

        _spare = new WeakReference<float[]>(_coverage);
    }

    private struct Row
    {
        internal int First;
        internal int Last;
        internal int SolidFrom;
        internal int SolidTo;
    }

    internal int Left { get; }

    internal int Top { get; }

    internal int Width { get; }

    internal int Height { get; }

    /// <summary>The frame rectangle this mask covers, already clipped to the frame.</summary>
    internal CaptureRegion Bounds => new(Left, Top, Width, Height);

    /// <summary>
    /// A copy of the frame under this mask, to be handed back to
    /// <see cref="KeepInside"/> once something has rewritten it.
    /// </summary>
    internal byte[] Snapshot(byte[] framePixels, int frameWidth)
    {
        var copy = new byte[checked(Width * Height * 4)];
        for (var row = 0; row < Height; row++)
        {
            Buffer.BlockCopy(framePixels, (((Top + row) * frameWidth) + Left) * 4, copy, row * Width * 4, Width * 4);
        }

        return copy;
    }

    /// <summary>
    /// Puts <paramref name="before"/> back wherever this mask does not cover, so an
    /// operation that ran over the whole rectangle only survives inside the shape.
    /// </summary>
    /// <remarks>
    /// What a rotated region effect needs. Blurring or pixelating cannot be done along a
    /// turned axis — every one of them walks rows and columns of the frame — so the effect
    /// runs over the upright rectangle the shape sits in and this takes back the corners
    /// that were never inside it. The mask's fractional edge is kept, so the boundary of a
    /// redaction is as smooth as the shape's own outline rather than a staircase.
    /// </remarks>
    internal void KeepInside(byte[] framePixels, int frameWidth, byte[] before)
    {
        ArgumentNullException.ThrowIfNull(before);

        for (var y = 0; y < Height; y++)
        {
            for (var x = 0; x < Width; x++)
            {
                var coverage = _coverage[(y * Width) + x];
                if (coverage >= 1)
                {
                    continue;
                }

                var from = ((y * Width) + x) * 4;
                var to = (((Top + y) * frameWidth) + Left + x) * 4;
                for (var channel = 0; channel < 4; channel++)
                {
                    framePixels[to + channel] = Blend(before[from + channel], framePixels[to + channel], coverage);
                }
            }
        }
    }

    /// <summary>
    /// Allocates a mask covering <paramref name="bounds"/> grown by
    /// <paramref name="inflate"/> and clipped to the frame, or null when the
    /// annotation lies entirely outside the frame.
    /// </summary>
    internal static CoverageMask? ForBounds(CaptureRegion bounds, double inflate, int frameWidth, int frameHeight)
    {
        var left = Math.Max(0, (int)Math.Floor(bounds.X - inflate));
        var top = Math.Max(0, (int)Math.Floor(bounds.Y - inflate));
        var right = Math.Min(frameWidth, (int)Math.Ceiling(bounds.X + bounds.Width + inflate));
        var bottom = Math.Min(frameHeight, (int)Math.Ceiling(bounds.Y + bounds.Height + inflate));
        if (right <= left || bottom <= top)
        {
            return null;
        }

        return new CoverageMask(left, top, right - left, bottom - top);
    }

    internal void AddDisc(double centerX, double centerY, double radius)
    {
        var left = Math.Max(Left, (int)Math.Floor(centerX - radius - 1));
        var right = Math.Min(Left + Width - 1, (int)Math.Ceiling(centerX + radius + 1));
        var top = Math.Max(Top, (int)Math.Floor(centerY - radius - 1));
        var bottom = Math.Min(Top + Height - 1, (int)Math.Ceiling(centerY + radius + 1));

        for (var y = top; y <= bottom; y++)
        {
            var deltaY = y + 0.5 - centerY;
            var reach = ((radius + 0.5) * (radius + 0.5)) - (deltaY * deltaY);
            if (reach < 0)
            {
                continue;
            }

            // A pixel wider than the disc is on either side, so that rounding here never
            // decides a pixel: every one at the edge is still asked its own distance.
            var half = Math.Sqrt(reach);
            var from = Math.Max(left, (int)Math.Floor(centerX - half) - 1);
            var to = Math.Min(right, (int)Math.Ceiling(centerX + half));

            var inside = radius > 0.5 ? ((radius - 0.5) * (radius - 0.5)) - (deltaY * deltaY) : -1;
            if (inside > 0)
            {
                var halfInside = Math.Sqrt(inside);
                var solidFrom = Math.Max(from, (int)Math.Ceiling(centerX - halfInside) + 1);
                var solidTo = Math.Min(to, (int)Math.Floor(centerX + halfInside) - 2);
                if (solidFrom <= solidTo)
                {
                    AddEdge(y, from, solidFrom - 1, centerX, deltaY, radius);
                    Fill(y - Top, solidFrom - Left, solidTo - Left + 1);
                    AddEdge(y, solidTo + 1, to, centerX, deltaY, radius);
                    continue;
                }
            }

            AddEdge(y, from, to, centerX, deltaY, radius);
        }
    }

    private void AddEdge(int y, int from, int to, double centerX, double deltaY, double radius)
    {
        if (from > to)
        {
            return;
        }

        var row = y - Top;
        Touch(row, from - Left, to - Left);
        var line = _coverage.AsSpan(row * Width, Width);

        for (var x = from; x <= to; x++)
        {
            ref var covered = ref line[x - Left];
            if (covered >= 1)
            {
                continue;
            }

            var deltaX = x + 0.5 - centerX;
            var distance = Math.Sqrt(deltaX * deltaX + deltaY * deltaY);

            // One pixel of linear falloff at the edge is a cheap, stable
            // approximation of exact area coverage.
            var coverage = Math.Clamp(radius + 0.5 - distance, 0, 1);
            if (coverage > covered)
            {
                covered = (float)coverage;
            }
        }
    }

    /// <summary>Covers a run of one row completely; <paramref name="to"/> is past its end.</summary>
    private void Fill(int row, int from, int to)
    {
        Touch(row, from, to - 1);
        ref var known = ref _rows[row];
        var line = _coverage.AsSpan(row * Width, Width);

        if (known.SolidFrom < known.SolidTo && from <= known.SolidTo && to >= known.SolidFrom)
        {
            if (from < known.SolidFrom)
            {
                line[from..known.SolidFrom].Fill(1);
                known.SolidFrom = from;
            }

            if (to > known.SolidTo)
            {
                line[known.SolidTo..to].Fill(1);
                known.SolidTo = to;
            }

            return;
        }

        line[from..to].Fill(1);
        known.SolidFrom = from;
        known.SolidTo = to;
    }

    private void Touch(int row, int from, int to)
    {
        ref var known = ref _rows[row];
        known.First = Math.Min(known.First, from);
        known.Last = Math.Max(known.Last, to);
    }

    /// <summary>Adds an axis-aligned rectangle with exact fractional edge coverage.</summary>
    internal void AddRectangle(CaptureRegion region)
    {
        var left = Math.Max(Left, (int)Math.Floor(region.X));
        var right = Math.Min(Left + Width - 1, (int)Math.Ceiling(region.X + region.Width));
        var top = Math.Max(Top, (int)Math.Floor(region.Y));
        var bottom = Math.Min(Top + Height - 1, (int)Math.Ceiling(region.Y + region.Height));

        for (var y = top; y <= bottom; y++)
        {
            var overlapY = Math.Clamp(Math.Min(region.Y + region.Height, y + 1) - Math.Max(region.Y, y), 0, 1);
            if (overlapY <= 0)
            {
                continue;
            }

            // Everything between the two fractional columns of a whole row is covered.
            if (overlapY >= 1 && right - left > 2)
            {
                Fill(y - Top, left + 1 - Left, right - 1 - Left);
            }

            for (var x = left; x <= right; x++)
            {
                if (overlapY >= 1 && x == left + 1 && right - left > 2)
                {
                    x = right - 1;
                }

                var overlapX = Math.Clamp(Math.Min(region.X + region.Width, x + 1) - Math.Max(region.X, x), 0, 1);
                Accumulate(x, y, overlapX * overlapY);
            }
        }
    }

    /// <summary>
    /// Adds a filled polygon, antialiased along every edge.
    /// </summary>
    /// <remarks>
    /// Scanline fill with four sample rows per pixel. The horizontal coverage of a span
    /// is exact — a span knows where it starts and ends within a pixel — so only the
    /// vertical direction is sampled, which is where an arrow head's sloping edges need
    /// it and where a stamped disc would be too coarse to help.
    /// </remarks>
    internal void AddPolygon(IReadOnlyList<CapturePoint> polygon)
    {
        ArgumentNullException.ThrowIfNull(polygon);

        // Two points enclose no area, so there is nothing to fill.
        if (polygon.Count < 3)
        {
            return;
        }

        const int SamplesPerRow = 4;
        var firstRow = Math.Max(Top, (int)Math.Floor(polygon.Min(point => point.Y)));
        var lastRow = Math.Min(Top + Height - 1, (int)Math.Ceiling(polygon.Max(point => point.Y)));

        var row = new double[Width];
        var crossings = new List<double>();
        var edges = Edges(polygon);
        var active = new List<Edge>();
        var next = 0;

        for (var y = firstRow; y <= lastRow; y++)
        {
            Array.Clear(row);
            var first = Width;
            var last = -1;

            for (var sample = 0; sample < SamplesPerRow; sample++)
            {
                var sampleY = y + ((sample + 0.5) / SamplesPerRow);
                for (; next < edges.Length && edges[next].Top <= sampleY; next++)
                {
                    active.Add(edges[next]);
                }

                active.RemoveAll(edge => sampleY >= edge.Bottom);
                CrossingsAt(active, sampleY, crossings);

                // Pairs, not singles: between one crossing and the next the sample row is
                // inside the polygon, which is what fills a concave shape correctly too.
                for (var pair = 0; pair + 1 < crossings.Count; pair += 2)
                {
                    AddSpan(row, crossings[pair], crossings[pair + 1], 1d / SamplesPerRow, ref first, ref last);
                }
            }

            for (var x = first; x <= last; x++)
            {
                Accumulate(Left + x, y, Math.Min(row[x], 1));
            }
        }
    }

    internal void Composite(byte[] framePixels, int frameWidth, AnnotationColor color, double opacity)
    {
        var alpha = color.Alpha / 255d * opacity;
        if (alpha <= 0)
        {
            return;
        }

        // Most of a filled shape is covered completely, where each channel is the same
        // sum of the colour and whichever of 256 values is underneath.
        var solid = new byte[3 * 256];
        for (var value = 0; value < 256; value++)
        {
            solid[value] = Blend((byte)value, color.Blue, alpha);
            solid[256 + value] = Blend((byte)value, color.Green, alpha);
            solid[512 + value] = Blend((byte)value, color.Red, alpha);
        }

        var paint = color.Blue | ((uint)color.Green << 8) | ((uint)color.Red << 16) | 0xFF000000;
        var one = BitConverter.SingleToInt32Bits(1);

        RowBands.Run(Height, Width, (firstRow, lastRow) =>
        {
            for (var y = firstRow; y < lastRow; y++)
            {
                var (first, last) = (_rows[y].First, _rows[y].Last);
                if (last < first)
                {
                    continue;
                }

                // Compared as bits, which is what lets the runtime look at several at once.
                var bits = MemoryMarshal.Cast<float, int>(_coverage.AsSpan(y * Width, last + 1));
                var line = framePixels.AsSpan((((Top + y) * frameWidth) + Left) * 4, (last + 1) * 4);

                for (var x = first; x <= last;)
                {
                    var empty = bits[x..].IndexOfAnyExcept(0);
                    if (empty < 0)
                    {
                        break;
                    }

                    x += empty;
                    if (bits[x] == one)
                    {
                        var run = bits[x..].IndexOfAnyExcept(one);
                        run = run < 0 ? last + 1 - x : run;
                        var under = line.Slice(x * 4, run * 4);
                        if (alpha >= 1)
                        {
                            MemoryMarshal.Cast<byte, uint>(under).Fill(paint);
                        }
                        else
                        {
                            for (var offset = 0; offset < under.Length; offset += 4)
                            {
                                under[offset] = solid[under[offset]];
                                under[offset + 1] = solid[256 + under[offset + 1]];
                                under[offset + 2] = solid[512 + under[offset + 2]];
                                under[offset + 3] = byte.MaxValue;
                            }
                        }

                        x += run;
                        continue;
                    }

                    var blend = BitConverter.Int32BitsToSingle(bits[x]) * alpha;
                    var pixel = line.Slice(x * 4, 4);
                    pixel[0] = Blend(pixel[0], color.Blue, blend);
                    pixel[1] = Blend(pixel[1], color.Green, blend);
                    pixel[2] = Blend(pixel[2], color.Red, blend);
                    pixel[3] = byte.MaxValue;
                    x++;
                }
            }
        });
    }

    private readonly record struct Edge(double Top, double Bottom, CapturePoint From, CapturePoint To);

    /// <summary>
    /// The polygon's sloping edges from the top down, so a scan takes each up once as it
    /// reaches it. A large ellipse has thousands, and looking through all of them again for
    /// every sample row was most of what filling one cost.
    /// </summary>
    private static Edge[] Edges(IReadOnlyList<CapturePoint> polygon)
    {
        var edges = new List<Edge>(polygon.Count);
        for (var index = 0; index < polygon.Count; index++)
        {
            var from = polygon[index];
            var to = polygon[(index + 1) % polygon.Count];
            if (from.Y != to.Y)
            {
                edges.Add(new Edge(Math.Min(from.Y, to.Y), Math.Max(from.Y, to.Y), from, to));
            }
        }

        edges.Sort((one, other) => one.Top.CompareTo(other.Top));
        return [.. edges];
    }

    /// <summary>
    /// Where the edges cross one sample row, in order across the mask.
    /// </summary>
    /// <remarks>
    /// An edge counts at its upper end and not its lower one. Counting both would find
    /// two crossings where two edges meet at a vertex, and the fill would stop there.
    /// </remarks>
    private static void CrossingsAt(List<Edge> edges, double sampleY, List<double> crossings)
    {
        crossings.Clear();
        foreach (var (_, _, from, to) in edges)
        {
            crossings.Add(from.X + ((sampleY - from.Y) / (to.Y - from.Y) * (to.X - from.X)));
        }

        crossings.Sort();
    }

    private void AddSpan(double[] row, double startX, double endX, double weight, ref int touchedFirst, ref int touchedLast)
    {
        var first = Math.Max(Left, (int)Math.Floor(startX));
        var last = Math.Min(Left + Width - 1, (int)Math.Ceiling(endX));
        if (last < first)
        {
            return;
        }

        touchedFirst = Math.Min(touchedFirst, first - Left);
        touchedLast = Math.Max(touchedLast, last - Left);

        for (var x = first; x <= last; x++)
        {
            var overlap = Math.Clamp(Math.Min(endX, x + 1) - Math.Max(startX, x), 0, 1);
            if (overlap > 0)
            {
                row[x - Left] += overlap * weight;
            }
        }
    }

    private void Accumulate(int frameX, int frameY, double coverage)
    {
        if (coverage <= 0)
        {
            return;
        }

        var index = (frameY - Top) * Width + (frameX - Left);
        if (index < 0 || index >= Width * Height)
        {
            return;
        }

        // Maximum, not sum: overlapping stamps of one stroke must not compound.
        if (coverage > _coverage[index])
        {
            _coverage[index] = (float)coverage;
            Touch(frameY - Top, frameX - Left, frameX - Left);
        }
    }

    private static byte Blend(byte destination, byte source, double alpha)
    {
        return (byte)Math.Clamp(Math.Round(destination * (1 - alpha) + source * alpha), byte.MinValue, byte.MaxValue);
    }
}
