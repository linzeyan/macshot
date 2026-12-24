using Macshot.Windows.Core.Annotations;
using Macshot.Windows.Core.Capture;

namespace Macshot.Windows.Core.Imaging;

/// <summary>
/// Redraws one capture's annotations again and again, as the live preview does, without
/// drawing the ones that have not changed again each time.
/// </summary>
/// <remarks>
/// <para>
/// The picture is <see cref="AnnotationRasterizer.RenderInto"/>'s, drawn by the same steps
/// in the same order: the region effects, the dim round the spotlights, then the marks. What
/// is kept is the picture as it stood after the steps the last two frames had in common.
/// While a mark is being drawn that is every mark but the one under the pointer, so what a
/// pointer move costs stops growing with what is already on the capture.
/// </para>
/// <para>
/// Marks are told apart by reference. They are immutable and an edit is a new one, which is
/// what makes that enough. The caller's own have to be handed in rather than copies of them:
/// that is why the shift onto the crop is done here, and only for what is drawn.
/// </para>
/// </remarks>
public sealed class AnnotationLayers
{
    private readonly int _width;
    private readonly int _height;
    private byte[] _baseline;
    private readonly double _shiftX;
    private readonly double _shiftY;

    private Steps _last = Steps.None;
    private byte[]? _settled;
    private int _settledCount;

    /// <param name="baseline">The capture with nothing drawn on it. Read, never written.</param>
    /// <param name="origin">
    /// Where the capture's top left pixel is in the coordinates the marks are held in.
    /// </param>
    public AnnotationLayers(int width, int height, byte[] baseline, CapturePoint origin)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        ArgumentNullException.ThrowIfNull(baseline);
        if (baseline.Length != checked(width * height * 4))
        {
            throw new ArgumentException("The pixel buffer does not match the frame dimensions.", nameof(baseline));
        }

        _width = width;
        _height = height;
        _baseline = baseline;
        _shiftX = -origin.X;
        _shiftY = -origin.Y;
    }

    /// <summary>
    /// Goes on with another picture of the same size under the same marks — the capture
    /// after an adjustment was moved.
    /// </summary>
    public void Rebase(byte[] baseline)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        if (baseline.Length != _baseline.Length)
        {
            throw new ArgumentException("The pixel buffer does not match the frame dimensions.", nameof(baseline));
        }

        _baseline = baseline;
        _settledCount = 0;
    }

    public void RenderInto(byte[] destination, IEnumerable<Annotation> annotations)
    {
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentNullException.ThrowIfNull(annotations);
        if (destination.Length != _baseline.Length)
        {
            throw new ArgumentException(
                "The destination buffer does not match the frame dimensions.",
                nameof(destination));
        }

        var steps = Steps.Of(annotations);
        var common = steps.SharedWith(_last);

        // What was kept is only of use while every step in it is still the same one.
        if (_settledCount > common)
        {
            _settledCount = 0;
        }

        // The first frame of a drag is also where the buffer is first worth having: until
        // then there is nothing drawn that a second frame would draw again.
        if (common > _settledCount && steps.AnythingDrawnIn(common))
        {
            if (_settledCount == 0)
            {
                _settled ??= new byte[_baseline.Length];
                _baseline.CopyTo(_settled.AsSpan());
            }

            Draw(_settled!, steps, _settledCount, common);
            _settledCount = common;
        }

        (_settledCount > 0 ? _settled! : _baseline).CopyTo(destination.AsSpan());
        Draw(destination, steps, _settledCount, steps.Count);
        _last = steps;
    }

    private void Draw(byte[] pixels, Steps steps, int from, int to)
    {
        for (var index = from; index < to; index++)
        {
            if (index == steps.Effects.Count)
            {
                AnnotationRasterizer.Spotlight(
                    pixels, _width, _height, [.. steps.Spotlights.Select(Placed)]);
                continue;
            }

            var mark = Placed(index < steps.Effects.Count
                ? steps.Effects[index]
                : steps.Marks[index - steps.Effects.Count - 1]);
            mark.Style.Validate();
            AnnotationRasterizer.DrawAnnotation(pixels, _width, _height, mark);
        }
    }

    private Annotation Placed(Annotation mark) =>
        _shiftX == 0 && _shiftY == 0 ? mark : mark.Translate(_shiftX, _shiftY);

    /// <summary>
    /// One frame as the order it is drawn in: each region effect, one step for the dim, and
    /// each mark.
    /// </summary>
    private sealed record Steps(
        List<Annotation> Effects,
        List<Annotation> Spotlights,
        List<Annotation> Marks)
    {
        internal static Steps None { get; } = new([], [], []);

        internal int Count => Effects.Count + 1 + Marks.Count;

        internal static Steps Of(IEnumerable<Annotation> annotations)
        {
            var steps = new Steps([], [], []);
            foreach (var mark in annotations)
            {
                (mark.IsRegionEffect ? steps.Effects : steps.Marks).Add(mark);
                if (mark.Tool == AnnotationTool.Highlight)
                {
                    steps.Spotlights.Add(mark);
                }
            }

            return steps;
        }

        /// <summary>How many steps from the start are the same ones in both.</summary>
        internal int SharedWith(Steps other)
        {
            var effects = Shared(Effects, other.Effects);
            if (effects < Effects.Count
                || effects < other.Effects.Count
                || Spotlights.Count != other.Spotlights.Count
                || Shared(Spotlights, other.Spotlights) < Spotlights.Count)
            {
                return effects;
            }

            return effects + 1 + Shared(Marks, other.Marks);
        }

        internal bool AnythingDrawnIn(int count) =>
            Effects.Count > 0 ? count > 0 : count > 1 || (count == 1 && Spotlights.Count > 0);

        private static int Shared(List<Annotation> one, List<Annotation> other)
        {
            var length = Math.Min(one.Count, other.Count);
            for (var index = 0; index < length; index++)
            {
                if (!ReferenceEquals(one[index], other[index]))
                {
                    return index;
                }
            }

            return length;
        }
    }
}
