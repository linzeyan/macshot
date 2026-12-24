using System.Runtime.InteropServices.WindowsRuntime;
using Macshot.Windows.Core.Annotations;
using Macshot.Windows.Core.Capture;
using Macshot.Windows.Core.Imaging;
using Macshot.Windows.Services;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace Macshot.Windows.Rendering;

/// <summary>
/// The live annotation preview: the selected pixels with the annotations composited
/// in, rendered by the same Core rasterizer that produces the delivered image.
/// </summary>
/// <remarks>
/// <para>
/// This is decision D3 made real. The preview used to draw XAML shapes while the
/// export rasterized on the CPU, so the two agreed on geometry but not on pixels,
/// and any tool the shapes could not express — pixelate, blur — could not be
/// offered at all. Here the preview <em>is</em> the export: what the user sees is
/// the buffer that gets encoded.
/// </para>
/// <para>
/// It covers the selection only, not the whole display. That is the point rather
/// than an optimization: the delivered image is the selection, so previewing
/// exactly that area is what makes the two identical. It also keeps the per-move
/// cost proportional to what was selected instead of to the size of the monitor.
/// </para>
/// </remarks>
public sealed class RasterAnnotationPreview
{
    private readonly CaptureRegion _region;
    private CapturedFrame _baseFrame;
    private readonly AnnotationLayers _layers;
    private readonly byte[] _pixels;
    private readonly WriteableBitmap _bitmap;
    private readonly Canvas _layer;
    private readonly Image _image;

    public RasterAnnotationPreview(
        Canvas layer,
        IFramePlacement placement,
        CapturedFrame selection,
        CaptureRegion region)
    {
        ArgumentNullException.ThrowIfNull(layer);
        ArgumentNullException.ThrowIfNull(placement);
        ArgumentNullException.ThrowIfNull(selection);

        _region = region;
        _baseFrame = selection;
        _layers = new AnnotationLayers(
            selection.Width,
            selection.Height,
            MakeOpaque(selection.BgraPixels),
            new CapturePoint(region.X, region.Y));
        _pixels = new byte[selection.BgraPixels.Length];
        _bitmap = new WriteableBitmap(selection.Width, selection.Height);

        _layer = layer;
        var image = new Image
        {
            Source = _bitmap,

            // The bitmap is in capture pixels and the canvas is in layout units, so
            // both corners are converted and the image is stretched between them.
            Stretch = Stretch.Fill,
            IsHitTestVisible = false,
        };

        _image = image;
        Place(placement);
        layer.Children.Add(image);
    }

    private void Place(IFramePlacement placement)
    {
        var topLeft = placement.ToLayout(new CapturePoint(_region.X, _region.Y));
        var bottomRight = placement.ToLayout(new CapturePoint(_region.Right, _region.Bottom));
        Canvas.SetLeft(_image, topLeft.X);
        Canvas.SetTop(_image, topLeft.Y);
        _image.Width = Math.Max(0, bottomRight.X - topLeft.X);
        _image.Height = Math.Max(0, bottomRight.Y - topLeft.Y);
    }

    /// <summary>
    /// Goes on with other pixels for the same region, when that is what these are.
    /// </summary>
    /// <remarks>
    /// An Adjust slider asks for this as often as it moves. Everything here but the pixels
    /// stays right, and at 4K building it again was 100MB and a new bitmap a step.
    /// </remarks>
    /// <returns>False when the region is another one and a new preview has to be built.</returns>
    public bool TryReplace(CapturedFrame selection, CaptureRegion region, IFramePlacement placement)
    {
        ArgumentNullException.ThrowIfNull(selection);
        ArgumentNullException.ThrowIfNull(placement);

        if (region != _region || selection.Width != _baseFrame.Width || selection.Height != _baseFrame.Height)
        {
            return false;
        }

        _baseFrame = selection;
        _layers.Rebase(MakeOpaque(selection.BgraPixels));
        Place(placement);
        return true;
    }

    /// <summary>
    /// The live buffer and the part of the capture it covers, for the colour sampler.
    /// </summary>
    /// <remarks>
    /// Uncopied, unlike <see cref="ToFrame"/>: the sampler reads a pixel per pointer move,
    /// and cloning the selection each time to read one of them would cost more than
    /// rendering it did. Nothing outside this class writes to it.
    /// </remarks>
    public RenderedRegion Rendered => new(_pixels, _baseFrame.Width, _baseFrame.Height, _region);

    /// <summary>
    /// The pixels on screen right now, as a frame that can be delivered directly.
    /// Copied because rendering keeps writing into the live buffer.
    /// </summary>
    public CapturedFrame ToFrame() => new(
        _baseFrame.VirtualX,
        _baseFrame.VirtualY,
        _baseFrame.Width,
        _baseFrame.Height,
        (byte[])_pixels.Clone(),
        _baseFrame.Scale);

    /// <summary>
    /// The marks in the archived image's own coordinates, ready to be put beside it.
    /// </summary>
    /// <remarks>
    /// The shift is the one <see cref="AnnotationLayers"/> does, for the same reason and from
    /// the same place: annotations are held against the whole virtual desktop, and what is
    /// archived is the crop. Doing it here rather than at the call site is what keeps
    /// the two from drifting — a mark archived at desktop coordinates would reopen
    /// somewhere off the edge of the picture.
    /// </remarks>
    public IReadOnlyList<Annotation> Archivable(IEnumerable<Annotation> annotations)
    {
        ArgumentNullException.ThrowIfNull(annotations);

        return [.. annotations.Select(annotation => annotation.Translate(-_region.X, -_region.Y))];
    }

    /// <summary>
    /// Takes the preview off the overlay.
    /// </summary>
    /// <remarks>
    /// A preview is built around one region: its buffers, its bitmap, and where on the
    /// canvas it sits are all fixed at construction, because that is what keeps the
    /// per-move cost to a rasterize rather than an allocation. Adjusting the selection
    /// therefore means a new preview, and the old image has to go — left behind it would
    /// keep showing the pixels of a region that is no longer selected.
    /// </remarks>
    public void Detach() => _layer.Children.Remove(_image);

    /// <summary>
    /// Redraws the selection with these marks on it. Not called until there is a first set
    /// of them, so <see cref="AnnotationCanvasView.Present"/> does right after building this.
    /// </summary>
    public void Render(IEnumerable<Annotation> annotations)
    {
        ArgumentNullException.ThrowIfNull(annotations);

        _layers.RenderInto(_pixels, annotations);

        using var stream = _bitmap.PixelBuffer.AsStream();
        stream.Write(_pixels, 0, _pixels.Length);
        _bitmap.Invalidate();
    }

    /// <summary>
    /// BitBlt leaves the alpha byte undefined, and a <see cref="WriteableBitmap"/> is
    /// always premultiplied BGRA — it has no "ignore alpha" mode like the encoder
    /// does. Left alone, a screenshot whose alpha happened to be zero would preview
    /// as nothing at all. Forcing it once on the baseline also gives annotations
    /// blended on top an opaque destination. A capture that is opaque already is used as
    /// it is: nothing writes to the baseline, and a copy of it is another screen.
    /// </summary>
    private static byte[] MakeOpaque(byte[] bgraPixels)
    {
        var translucent = 3;
        while (translucent < bgraPixels.Length && bgraPixels[translucent] == byte.MaxValue)
        {
            translucent += 4;
        }

        if (translucent >= bgraPixels.Length)
        {
            return bgraPixels;
        }

        var opaque = (byte[])bgraPixels.Clone();
        for (var index = 3; index < opaque.Length; index += 4)
        {
            opaque[index] = byte.MaxValue;
        }

        return opaque;
    }
}
