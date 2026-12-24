using Macshot.Windows.Core.Capture;
using Macshot.Windows.Core.Imaging;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Streams;

namespace Macshot.Windows.Recording;

/// <summary>What came of writing a video out as a GIF.</summary>
/// <param name="Frames">How many frames reached the file.</param>
/// <param name="Truncated">
/// Whether the frame ceiling stopped it early, so the caller can say so rather than hand
/// back a GIF that quietly ends before the recording does.
/// </param>
public sealed record GifExportResult(int Frames, bool Truncated);

/// <summary>
/// Writes part of a video out as an animated GIF.
/// </summary>
/// <remarks>
/// <para>
/// The video editor's GIF export. <c>ScreenRecorder</c> writes a GIF while the screen is
/// being recorded, from frames Windows hands it; this one starts from a file that already
/// exists, and reads it through <see cref="RecordingFrames"/>.
/// </para>
/// </remarks>
public static class GifExporter
{
    private const float Dpi = 96f;

    /// <remarks>
    /// All of it off the calling thread, which is the editor's window: a GIF is written in
    /// blocks of 255 bytes, and an encoder made on a window's thread goes back through that
    /// thread for every one. On the VM (4 cores) 112 frames of 2038x1588 took 175 seconds
    /// from the editor and 29 from here.
    /// </remarks>
    public static Task<GifExportResult> WriteAsync(
        StorageFile source,
        StorageFile destination,
        VideoTrim trim,
        int width,
        int height,
        int frameRate,
        IProgress<double>? progress = null,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);

        return Task.Run(
            () => WriteFramesAsync(source, destination, trim, width, height, frameRate, progress, cancellation),
            cancellation);
    }

    private static async Task<GifExportResult> WriteFramesAsync(
        StorageFile source,
        StorageFile destination,
        VideoTrim trim,
        int width,
        int height,
        int frameRate,
        IProgress<double>? progress,
        CancellationToken cancellation)
    {
        var rate = Math.Clamp(frameRate, GifRecordingPlan.MinFrameRate, GifRecordingPlan.MaxFrameRate);

        // The rate asked for, at both ends of the export. A GIF stores a delay in whole
        // hundredths of a second, so 15 a second is 6.67 of them and cannot be written as
        // one number. Taking round(100 / rate) and sampling at that — 7 hundredths — does
        // keep the file in step with the source, which is why it was written that way; but
        // it quietly delivers 14.3 frames a second when the picker offered 15. Rounding
        // each delay against the running total spends 7, 6, 7, 7 instead: still in step,
        // and at the rate that was chosen. It is also how the recording path has written
        // one all along, and what macshot changed its own encoder to do
        // (GIFEncoder.swift:frameProperties) — one tree should not hold two GIF writers
        // that disagree about time.
        var step = 1.0 / rate;
        var timing = new GifFrameTiming();

        using var frames = new RecordingFrames(source.Path);

        using var output = await destination.OpenAsync(FileAccessMode.ReadWrite);

        // Truncated first: the file may already exist, and a shorter GIF written over a
        // longer one would otherwise keep the old one's tail.
        output.Size = 0;

        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.GifEncoderId, output);
        await SetLoopingAsync(encoder);

        var written = 0;
        var truncated = false;

        for (var index = 0; ; index++)
        {
            // Multiplied out rather than accumulated. Twenty additions of a tenth land a
            // hair *below* two seconds, so a trim whose length the step divides exactly
            // gets one extra frame on the end of it — a two-second trim at ten a second
            // came out twenty-one frames long.
            var at = trim.Start + (index * step);

            if (at >= trim.End)
            {
                break;
            }

            cancellation.ThrowIfCancellationRequested();

            if (written >= GifRecordingPlan.MaximumFrames)
            {
                truncated = true;
                break;
            }

            var pixels = FrameScaler.Downscale(
                frames.At(at), frames.Width, frames.Height, width, height);

            if (written > 0)
            {
                // The encoder starts on a frame of its own, so this moves on only once
                // there is something already written to move on from.
                await encoder.GoToNextFrameAsync();
            }

            encoder.SetPixelData(
                BitmapPixelFormat.Bgra8,

                // As everywhere else macshot encodes a capture: the alpha byte is
                // undefined, and honouring it would punch holes in the GIF.
                BitmapAlphaMode.Ignore,
                (uint)width,
                (uint)height,
                Dpi,
                Dpi,
                pixels);

            await encoder.BitmapProperties.SetPropertiesAsync(new BitmapPropertySet
            {
                {
                    "/grctlext/Delay",
                    new BitmapTypedValue((ushort)timing.Next(TimeSpan.FromSeconds(step)), PropertyType.UInt16)
                },
            });

            written++;
            progress?.Report(Math.Clamp((at - trim.Start) / Math.Max(trim.Duration, step), 0, 1));
        }

        if (written == 0)
        {
            throw new InvalidOperationException("The recording had no frame at the moment the export starts.");
        }

        await encoder.FlushAsync();
        return new GifExportResult(written, truncated);
    }

    /// <summary>
    /// Marks the GIF as looping forever.
    /// </summary>
    /// <remarks>
    /// A GIF plays once unless a Netscape application extension says otherwise. The block
    /// is the same one every encoder writes: the application name, then a sub-block of a
    /// loop count of zero, which means without end.
    /// </remarks>
    private static async Task SetLoopingAsync(BitmapEncoder encoder)
    {
        await encoder.BitmapContainerProperties.SetPropertiesAsync(new BitmapPropertySet
        {
            {
                "/appext/application",
                new BitmapTypedValue(System.Text.Encoding.ASCII.GetBytes("NETSCAPE2.0"), PropertyType.UInt8Array)
            },
            {
                "/appext/data",
                new BitmapTypedValue(new byte[] { 3, 1, 0, 0 }, PropertyType.UInt8Array)
            },
        });
    }
}
