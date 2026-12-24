using Macshot.Windows.Core.Annotations;
using Macshot.Windows.Core.Capture;
using Macshot.Windows.Core.Imaging;

namespace Macshot.Windows.Core.Tests.Imaging;

/// <summary>
/// The preview keeps what is settled between pointer moves, and the image that is delivered
/// is read from the preview. So every frame of it has to be the picture a render from
/// nothing would have made, whatever was kept from the one before.
/// </summary>
[TestClass]
public sealed class AnnotationLayersTests
{
    private const int Width = 160;
    private const int Height = 120;

    private static readonly CapturePoint Origin = new(300, 200);

    [TestMethod]
    public void EveryFrameOfAnEdit_IsWhatARenderFromNothingMakes()
    {
        var baseline = Noise();
        var layers = new AnnotationLayers(Width, Height, baseline, Origin);
        var shown = new byte[baseline.Length];
        var random = new Random(4);
        var marks = new List<Annotation>();

        for (var step = 0; step < 400; step++)
        {
            switch (random.Next(6))
            {
                case 0 or 1:
                    marks.Add(Mark(random));
                    break;
                case 2 when marks.Count > 0:
                    marks.RemoveAt(random.Next(marks.Count));
                    break;
                case 3 when marks.Count > 0:
                    // A drag: the mark under the pointer is a new one on every frame.
                    var held = random.Next(marks.Count);
                    marks[held] = marks[held].Translate(random.Next(-9, 9), random.Next(-9, 9));
                    break;
                case 4 when step % 40 == 0:
                    marks.Clear();
                    break;
            }

            layers.RenderInto(shown, marks);

            CollectionAssert.AreEqual(
                AnnotationRasterizer.Render(
                    Width, Height, baseline, marks.Select(mark => mark.Translate(-Origin.X, -Origin.Y))),
                shown,
                $"frame {step}, with {marks.Count} marks");
        }
    }

    [TestMethod]
    public void AnAdjustedCapture_IsDrawnUnderTheMarksAlreadyOnIt()
    {
        // An Adjust slider moves the picture and not the marks, so what was kept of the
        // marks drawn on the picture before it is all out of date.
        var random = new Random(11);
        var marks = Enumerable.Range(0, 12).Select(_ => Mark(random)).ToList();
        var before = Noise();
        var after = Array.ConvertAll(before, value => (byte)(255 - value));
        var layers = new AnnotationLayers(Width, Height, before, Origin);
        var shown = new byte[before.Length];

        layers.RenderInto(shown, marks);
        layers.RenderInto(shown, marks);
        layers.Rebase(after);
        layers.RenderInto(shown, marks);

        CollectionAssert.AreEqual(
            AnnotationRasterizer.Render(
                Width, Height, after, marks.Select(mark => mark.Translate(-Origin.X, -Origin.Y))),
            shown);
    }

    [TestMethod]
    public void TheCapture_IsNeverWrittenTo()
    {
        // The same array the clipboard and the archive are given: a mark that found its way
        // into it could not be taken off again.
        var baseline = Noise();
        var before = (byte[])baseline.Clone();
        var layers = new AnnotationLayers(Width, Height, baseline, Origin);
        var random = new Random(9);
        var marks = Enumerable.Range(0, 12).Select(_ => Mark(random)).ToList();

        for (var frame = 0; frame < 3; frame++)
        {
            layers.RenderInto(new byte[baseline.Length], marks);
        }

        CollectionAssert.AreEqual(before, baseline);
    }

    [TestMethod]
    public void AMarkThatCannotBeDrawn_IsRefusedTheWayTheExportRefusesIt()
    {
        var layers = new AnnotationLayers(Width, Height, Noise(), Origin);
        var broken = Annotation.Create(
            AnnotationTool.Line, Origin, new CapturePoint(Origin.X + 9, Origin.Y + 9),
            AnnotationStyle.Default with { StrokeWidth = 0 });

        Assert.ThrowsException<ArgumentOutOfRangeException>(
            () => layers.RenderInto(new byte[Width * Height * 4], [broken]));
    }

    private static Annotation Mark(Random random)
    {
        AnnotationTool[] tools =
        [
            AnnotationTool.Line, AnnotationTool.Rectangle, AnnotationTool.Ellipse, AnnotationTool.Censor,
            AnnotationTool.Censor, AnnotationTool.Highlight, AnnotationTool.Loupe, AnnotationTool.Marker,
        ];
        var tool = tools[random.Next(tools.Length)];
        var from = new CapturePoint(Origin.X + random.Next(Width), Origin.Y + random.Next(Height));
        var to = new CapturePoint(Origin.X + random.Next(Width), Origin.Y + random.Next(Height));
        return Annotation.Create(tool, from, to, AnnotationStyle.Default with
        {
            Opacity = random.Next(2) == 0 ? 1 : 0.4,
            StrokeWidth = random.Next(1, 14),
            ShapeFill = (ShapeFill)random.Next(3),
            CensorMode = (CensorMode)random.Next(4),
        });
    }

    private static byte[] Noise()
    {
        var pixels = new byte[Width * Height * 4];
        new Random(1).NextBytes(pixels);
        for (var alpha = 3; alpha < pixels.Length; alpha += 4)
        {
            pixels[alpha] = byte.MaxValue;
        }

        return pixels;
    }
}
