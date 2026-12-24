using System.Buffers;
using System.Diagnostics;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Threading.Channels;
using Macshot.Windows.Core.Capture;
using Macshot.Windows.Core.Imaging;
using Macshot.Windows.Core.Output;
using Microsoft.UI.Dispatching;

// Imported rather than qualified for the same reason as in GraphicsCaptureService:
// inside namespace Macshot.Windows the name "Windows" binds to Macshot.Windows.
using Windows.Foundation;
using Windows.Graphics;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using Windows.Graphics.Imaging;
using Windows.Media.Core;
using Windows.Media.MediaProperties;
using Windows.Media.Transcoding;
using Windows.Storage;
using Windows.Storage.Streams;

namespace Macshot.Windows.Services;

/// <summary>One finished recording, and what it took to make it.</summary>
/// <param name="AudioTracks">
/// Each source of the recording's sound, kept apart, or null when there was only one of
/// them to keep. This is what the merge panel weighs one against the other; the recording
/// itself carries them summed.
/// </param>
public sealed record RecordingResult(
    string Path,
    TimeSpan Duration,
    int Frames,
    int DroppedFrames,
    RecordedAudioTracks? AudioTracks = null);

/// <summary>
/// Which sounds a recording carries, if any.
/// </summary>
/// <remarks>
/// Both mix into one track rather than becoming two, for the reason
/// <see cref="AudioPlan"/> gives at length.
/// </remarks>
/// <param name="MicrophoneDeviceId">
/// Which microphone, or null for the one Windows would open. Carried here rather than
/// read from the settings where the endpoint is opened, so that what a recording listens
/// to is settled at the moment it is asked for — the same moment the switches are.
/// </param>
public readonly record struct RecordingAudio(
    bool SystemAudio,
    bool Microphone,
    string? MicrophoneDeviceId = null)
{
    /// <summary>Whether anything at all was asked for.</summary>
    public bool IsSilent => !SystemAudio && !Microphone;
}

/// <summary>
/// Records a display, as MP4 or as an animated GIF.
/// </summary>
/// <remarks>
/// <para>
/// This is what the move to <c>Windows.Graphics.Capture</c> was for. Recording is the
/// same capture item a screenshot opens, left running: the compositor hands over a
/// frame whenever the content changes.
/// </para>
/// <para>
/// The two formats want opposite things from those frames. MP4 wants them left where
/// they are — the surfaces go straight to the platform's H.264 encoder through a
/// <see cref="MediaStreamSource"/> and never come back to the CPU. GIF has no encoder
/// to hand them to, so every frame is copied down, shrunk, and written as its own
/// image. That difference is the whole shape of this file.
/// </para>
/// <para>
/// Everything here is compile-checked only. Nothing in continuous integration has a
/// compositor, an encoder, or a display, so the first real answer about whether a
/// recording plays comes from hardware.
/// </para>
/// </remarks>
public sealed class ScreenRecorder : IDisposable
{
    /// <summary>
    /// Frames the pool holds. More than one so the compositor can produce the next
    /// frame while the encoder still holds the last, and few enough that a stalled
    /// encoder falls behind by a fraction of a second rather than by a backlog it
    /// then plays back as slow motion.
    /// </summary>
    /// <remarks>
    /// Four rather than three because <see cref="Mp4Frames"/> keeps the last frame
    /// alive to hand over again while the screen is still, and a frame that is being
    /// held is one the pool cannot recycle.
    /// </remarks>
    private const int BufferCount = 4;

    /// <summary>
    /// Frames waiting to be encoded. Deliberately shallow, for the same reason: what
    /// a recording must not do is drift behind what is on screen.
    /// </summary>
    private const int QueueDepth = 3;

    private const double Dpi = 96;

    /// <summary>
    /// Guards <see cref="_running"/>, which the UI thread writes through
    /// <see cref="SetPaused"/> while the recording task replaces it.
    /// </summary>
    private readonly object _pauseGate = new();

    private IDirect3DDevice? _device;
    private bool _disposed;

    /// <summary>The stream being recorded, or null between recordings.</summary>
    private FrameStream? _running;

    /// <summary>Whether this build of Windows can record at all.</summary>
    public static bool IsSupported => GraphicsCaptureService.IsSupported;

    /// <summary>
    /// Holds or resumes the recording. A held recording keeps its file and its clock:
    /// the pause is absent from the result rather than present as a still.
    /// </summary>
    /// <remarks>
    /// Doing nothing when no recording is running is deliberate. The panel that calls
    /// this outlives the recording by a few seconds to say where the file went, and a
    /// pause pressed in that window is a no-op, not a failure.
    /// </remarks>
    public void SetPaused(bool paused)
    {
        lock (_pauseGate)
        {
            _running?.SetPaused(paused);
        }
    }

    /// <summary>
    /// Records one display until <paramref name="cancellation"/> asks it to stop, and
    /// writes it to <paramref name="path"/>.
    /// </summary>
    /// <remarks>
    /// Stopping is how a recording ends, so cancellation returns a finished file
    /// rather than throwing. The only failures raised are the ones that mean there is
    /// no file: no encoder, no capture item, nowhere to write.
    /// </remarks>
    /// <param name="region">
    /// The part of the display to keep, in that display's own pixels, or null for all
    /// of it. There is no crop in the capture API, so a region costs the frames a trip
    /// through main memory — see <see cref="CropperOrNull"/>.
    /// </param>
    /// <param name="frameRate">
    /// Frames a second, or null for whichever plan's own default the format calls for.
    /// The two plans clamp it to what they can encode, so a number out of range slows or
    /// smooths the recording rather than failing it.
    /// </param>
    /// <param name="audio">
    /// Which sounds to record. Ignored for GIF, which has nowhere to put them — as it
    /// is on macOS.
    /// </param>
    public async Task<RecordingResult> RecordDisplayAsync(
        nint monitorHandle,
        string path,
        RecordingFormat format,
        CancellationToken cancellation,
        CaptureRegion? region = null,
        int? frameRate = null,
        RecordingAudio audio = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        // Windows draws a yellow border round whatever a session captures, and for a display
        // that is the whole screen however small the region being recorded. Where it cannot
        // be switched off — all of Windows 10, and a Windows 11 whose privacy settings say
        // no — no session is opened: every frame is a screen copy, the path a recording the
        // compositor starves already takes, and on the Windows 10 VDI the border was reported
        // from that path ran at twenty frames a second. Asked before the item is opened so
        // that nothing is carried across the await.
        var copyScreen = !await GraphicsCaptureService.MayHideBorderAsync();

        var item = GraphicsCaptureService.OpenDisplay(monitorHandle);

        // Read now, on the thread that opened the item, rather than inside the closure
        // below. A retake runs on whichever thread the encoder asks for a sample on, and a
        // GraphicsCaptureItem is not agile on every Windows: the machine this fallback
        // exists for answered all three attempts with RPC_E_WRONG_THREAD and retired it
        // without once reaching the screen copy.
        var size = item.Size;

        // Resolved here rather than inside the recording, because the copy below has to blit
        // the region and nothing else: the whole screen would be several times the pixels for
        // the same frame. See ScreenCopy.
        var crop = CropperOrNull(size, region);

        // A screen copy, not another capture session. The compositor is what is failing on
        // the machine that needs this, GDI is a different subsystem, it is what a screenshot
        // already falls back to, and nothing in it is bound to a thread. See Retakes.
        //
        // One each, rather than one shared: the MP4 path takes its frame straight into the
        // buffer the encoder will read and gives that buffer back afterwards, and a GIF
        // frame is pixels the recording keeps. See ScreenCopyInto.
        //
        // Off the thread that asks, so that a copy runs while the recording waits out its
        // interval rather than after it. That matters most where the copies are the whole
        // recording: measured on the VM, a 600x400 region with no session was 22.8 frames a
        // second this way against 15.0 taken inline, on three buffers against four.
        return format == RecordingFormat.Gif
            ? await RecordGifAsync(
                item,
                () => Task.Run(() => ScreenCopy(monitorHandle, size, crop)),
                path,
                crop,
                null,
                frameRate ?? GifRecordingPlan.DefaultFrameRate,
                copyScreen,
                cancellation)
            : await RecordMp4Async(
                item,
                buffers => Task.Run(() => ScreenCopyInto(buffers, monitorHandle, size, crop)),
                path,
                crop,
                null,
                frameRate ?? RecordingPlan.DefaultFrameRate,
                audio,
                copyScreen,
                cancellation);
    }

    /// <summary>
    /// Records one window until <paramref name="cancellation"/> asks it to stop, and
    /// writes it to <paramref name="path"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The window's own capture item rather than a rectangle of the display, which is what
    /// makes this follow: the compositor renders that window's tree, so the recording holds
    /// the window wherever it is dragged to and holds only the window — a dialog or another
    /// app in front of it is simply not in the file.
    /// </para>
    /// <para>
    /// That is also what the overlays cost. The click ring, the keystroke pill and the
    /// webcam bubble are macshot's own windows laid over the desktop, and none of them is
    /// in this window's tree, so a window recording cannot carry any of the three. The
    /// caller leaves them down rather than showing the user three overlays that will not be
    /// in what they are recording.
    /// </para>
    /// <para>
    /// A window that is closed mid-recording closes its capture item, which ends the stream
    /// with what it has: the file is written rather than lost. Everything else the window
    /// can do — move, resize, minimize — is <see cref="WindowRecordingArea"/>'s.
    /// </para>
    /// </remarks>
    public Task<RecordingResult> RecordWindowAsync(
        CaptureWindow window,
        string path,
        RecordingFormat format,
        CancellationToken cancellation,
        int? frameRate = null,
        RecordingAudio audio = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var item = GraphicsCaptureService.OpenWindow(window.Id);
        var size = item.Size;

        // Both rectangles or neither: with nothing to compare, the whole item is kept and
        // the recording carries the invisible resize border rather than a guess at where
        // it is. Asked here rather than taken from the enumeration behind the overlay,
        // because that list was made before the user chose anything.
        var follow = WindowEnumerator.TryGetBounds(window.Id, out var windowRect, out var visible)
            ? WindowRecordingArea.Resolve(windowRect, visible, size.Width, size.Height)
            : WindowRecordingArea.Resolve(default, default, size.Width, size.Height);

        // Still a capture session here, unlike a display's: a window recording holds only
        // that window's tree, and a copy off the screen would carry whatever is in front of
        // it. Wrong pixels are worse than a still picture.
        //
        // On its own item, opened where the retake runs rather than shared with the
        // recording, for the reason RecordDisplayAsync gives. Kept once opened: every thread
        // the encoder raises a sample request on shares one apartment, and opening an item
        // ten times a second would cost more than the capture it is for. The device is not
        // in the same position — it is made multithread-protected on purpose and handed to
        // a frame pool created free-threaded, which is the API's own way of saying so.
        GraphicsCaptureItem? ours = null;
        Func<Task<(int Width, int Height, byte[] Pixels)?>> byHand =
            async () => await GraphicsCaptureService.CaptureItemAsync(
                Device(),
                ours ??= GraphicsCaptureService.OpenWindow(window.Id),
                includeCursor: true);

        // No crop: a window recording is trimmed by follow, which is the window's own
        // rectangle and moves with it, rather than by a fixed one cut out of a display.
        //
        // Never a copy of the screen, even where the border cannot be switched off, for the
        // reason above. There the border is round the window being recorded, which is at
        // least round the right thing.
        return format == RecordingFormat.Gif
            ? RecordGifAsync(
                item,
                byHand,
                path,
                null,
                follow,
                frameRate ?? GifRecordingPlan.DefaultFrameRate,
                copyScreen: false,
                cancellation)
            : RecordMp4Async(
                item,
                buffers => RetakeAsync(buffers, byHand, follow),
                path,
                null,
                follow,
                frameRate ?? RecordingPlan.DefaultFrameRate,
                audio,
                copyScreen: false,
                cancellation);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _device?.Dispose();
        _device = null;
    }

    private async Task<RecordingResult> RecordMp4Async(
        GraphicsCaptureItem item,
        Func<FrameBuffers, Task<LentBuffer?>> retake,
        string path,
        RecordedArea? crop,
        WindowRecordingArea? follow,
        int frameRate,
        RecordingAudio audio,
        bool copyScreen,
        CancellationToken cancellation)
    {
        var size = item.Size;

        // What each sample holds, which is what the stream has to be told and what the
        // profile is resolved from. The three cases are the whole item, a fixed rectangle
        // of a display, and the pinned rectangle of a window that may still resize.
        var sourceWidth = follow?.Width ?? crop?.Width ?? size.Width;
        var sourceHeight = follow?.Height ?? crop?.Height ?? size.Height;

        var plan = RecordingPlan.Resolve(sourceWidth, sourceHeight, frameRate);

        // One recording's worth, because every frame of one recording is the same size and
        // buffers outliving the recording that sized them would be held for nothing.
        // Declared before the stream and the frames so that it is disposed after them:
        // whatever is still holding a loan when the recording ends has to give it back
        // before the pool stops keeping what it is given. See FrameBuffers.Dispose.
        using var buffers = new FrameBuffers();

        // Before the recording's own session exists, so the two are never open at once,
        // and because this is the frame the recording may otherwise never be given. A
        // recording that copies the screen takes its first copy instead: a session opened
        // for one frame would flash the very border it is avoiding.
        var seed = copyScreen
            ? await retake(buffers)
            : SeedBuffer(buffers, await SeedPixelsAsync(item), crop, follow);

        using var frames = copyScreen
            ? new FrameStream(plan.FrameInterval, cancellation)
            : new FrameStream(
                Device(),
                item,
                plan.FrameInterval,
                await GraphicsCaptureService.MayHideBorderAsync(),
                cancellation);
        using var held = Holding(frames);
        using var video = new Mp4Frames(
            buffers,
            frames,
            crop,
            follow,
            plan.FrameInterval,
            seed,
            () => retake(buffers));

        // Null when nothing was asked for, and also when nothing could be opened — a
        // machine with no microphone records without one rather than not at all.
        using var track = audio.IsSilent
            ? null
            : AudioTrack.Open(audio.SystemAudio, audio.Microphone, audio.MicrophoneDeviceId);

        var source = BuildSource(sourceWidth, sourceHeight, track is not null);
        source.Starting += (_, args) =>
        {
            // Capture starts here rather than earlier, because here is when the
            // pipeline first wants a frame. Starting sooner would only fill the queue
            // with desktop from before the recording began.
            frames.Start();

            try
            {
                track?.Start();
            }
            catch (Exception exception)
            {
                // Caught for the reason FrameStream.Start catches its own, and it is the
                // same handler: nothing thrown from here reaches the recording. A
                // recording that silently lost its sound is worth having; one that
                // silently skipped the line below is not.
                DiagnosticLog.Write("The recording's audio would not start", exception);
            }

            args.Request.SetActualStartPosition(TimeSpan.Zero);
        };

        source.SampleRequested += async (_, args) =>
        {
            var request = args.Request;
            var deferral = request.GetDeferral();
            try
            {
                request.Sample = track is not null && request.StreamDescriptor is AudioStreamDescriptor
                    ? await track.NextSampleAsync(frames, cancellation)
                    : await video.NextAsync(request);
            }
            catch (Exception exception)
            {
                // Ending the stream is the only useful answer here: throwing out of a
                // deferred sample request tears the process down instead, and the
                // partial recording is still worth writing. The reason is kept rather
                // than dropped, because without it the only thing that reaches the user
                // is that the sink processed no samples — which is the symptom of every
                // failure on this path and the cause of none of them.
                video.Fail(exception);
                request.Sample = null;
            }
            finally
            {
                deferral.Complete();
            }
        };

        using var output = await OpenForWritingAsync(path);
        var transcoder = new MediaTranscoder { HardwareAccelerationEnabled = true };
        var prepared = await transcoder.PrepareMediaStreamSourceTranscodeAsync(
            source,
            output,
            BuildProfile(plan, track is not null));

        if (!prepared.CanTranscode)
        {
            output.Dispose();
            Discard(path);
            throw new InvalidOperationException(
                $"Windows cannot record to MP4 on this machine: {prepared.FailureReason}.");
        }

        try
        {
            await prepared.TranscodeAsync();
        }
        catch (Exception exception)
        {
            // Closed before the file is removed, because it is still open for writing
            // here. A failed recording must not be left on disk: a nought-byte file in
            // the pictures folder is indistinguishable from one that worked until it is
            // opened, and the panel has already said where it went.
            output.Dispose();
            Discard(path);

            throw new InvalidOperationException(
                $"Windows would not finish the recording: {(video.Failure ?? exception).Message}"
                    + $" ({video.Kept} frames captured, {video.Repeated} repeated while the screen"
                    + $" was still, {video.Retaken} taken by hand, {frames.Arrivals} arrivals,"
                    + $" {frames.Dropped} dropped, first"
                    + $" frame {(seed is null ? "not seeded" : "seeded")},"
                    + $" over {frames.Elapsed:mm\\:ss})",
                video.Failure ?? exception);
        }

        // Closed here rather than left to the using below, because closing is what finishes
        // the files each source was kept in — until then they carry the length they were
        // opened with, which is none, and the result would name a pair nothing can read.
        track?.Dispose();

        // Written whether or not tracing is on, unlike the rest of a recording's steps.
        // This one line is the only thing that says what a finished recording actually
        // contains, and the question it answers — why is my recording a still image —
        // cannot be asked until after the recording that would have to have been traced.
        // A recording is a deliberate act minutes apart, so one line costs nothing.
        DiagnosticLog.Write(
            (frames.HasSession
                ? $"recorded {video.Kept} frames from {frames.Arrivals} arrivals ({frames.Empty} empty),"
                    + $" {video.Repeated} repeated, {video.Retaken} taken by hand, {frames.Dropped} dropped,"
                : $"recorded {video.Retaken} frames copied off the screen, with no capture session,"
                    + $" {video.Repeated} repeated,")
                + $" first frame {(seed is null ? "not seeded" : "seeded")},"
                + $" first sample asked for at {At(video.FirstAsked)}, first new frame at {At(video.FirstFresh)},"
                + $" {buffers.Allocated} buffers ({buffers.AllocatedBytes / (1024.0 * 1024.0):0.#}MB)"
                + $" for {buffers.Lent} frames,"
                + $" over {frames.Elapsed:mm\\:ss}");

        // The compositor delivered nothing at all, which on a recording longer than a second
        // is a capture session that is not working rather than a screen that did not move:
        // opening a session delivers a frame whether anything changed or not. Said here
        // because it cannot be told from the file, and because it is the one condition under
        // which the by-hand path above is what produced the recording.
        if (frames.HasSession && video.Kept == 0)
        {
            DiagnosticLog.Write(
                frames.NotStarted is { } refusal
                    ? $"and the compositor was never asked: {refusal}"
                    : frames.Arrivals == 0
                        ? "the compositor never signalled a frame: nothing was wrong with collecting"
                            + " them, there were none"
                        : $"the compositor signalled {frames.Arrivals} times with nothing to collect:"
                            + " the frames were announced and then were not there");

            DiagnosticLog.Write(
                video.Retaken > 0
                    ? $"the recording is {video.Retaken} frames copied off the screen instead"
                    : "and none could be taken off the screen either: the recording is the single"
                        + " frame it started from, repeated for its whole length");
        }

        return new RecordingResult(path, frames.Elapsed, video.Kept, frames.Dropped, track?.SeparateTracks);

        static string At(TimeSpan? moment) => moment is { } at ? $"{at.TotalSeconds:0.00}s" : "never";
    }

    /// <summary>
    /// Records to an animated GIF: every frame copied down from the compositor,
    /// shrunk, and written as an image of its own.
    /// </summary>
    /// <remarks>
    /// A frame's delay is the time until the frame after it, so each one is held back
    /// until its successor arrives and can say how long it was on screen. Measuring
    /// forward from the nominal rate instead would make every hitch in the recording
    /// disappear from the file.
    /// </remarks>
    private async Task<RecordingResult> RecordGifAsync(
        GraphicsCaptureItem item,
        Func<Task<(int Width, int Height, byte[] Pixels)?>> byHand,
        string path,
        RecordedArea? crop,
        WindowRecordingArea? follow,
        int frameRate,
        bool copyScreen,
        CancellationToken cancellation)
    {
        var size = item.Size;
        var plan = GifRecordingPlan.Resolve(
            follow?.Width ?? crop?.Width ?? size.Width,
            follow?.Height ?? crop?.Height ?? size.Height,
            frameRate);

        var timing = new GifFrameTiming();

        // For the same reason the MP4 path takes one, and before the recording's own
        // session exists: see SeedPixelsAsync. Taken the way every other frame will be when
        // there is to be no session, for the reason the MP4 path gives.
        var seed = copyScreen
            ? await RetakeGifFrameAsync(byHand, plan, follow, TimeSpan.Zero)
            : SeedGifFrame(await SeedPixelsAsync(item), plan, crop, follow);

        using var frames = copyScreen
            ? new FrameStream(plan.FrameInterval, cancellation)
            : new FrameStream(
                Device(),
                item,
                plan.FrameInterval,
                await GraphicsCaptureService.MayHideBorderAsync(),
                cancellation);
        using var held = Holding(frames);
        using var output = await OpenForWritingAsync(path);

        // Made off this thread, which is a window's: a GIF is written in blocks of 255 bytes,
        // and the encoder comes back to the thread it was made on for each of them.
        var encoder = await Task.Run(async () =>
        {
            var made = await BitmapEncoder.CreateAsync(BitmapEncoder.GifEncoderId, output);
            await SetLoopingAsync(made);
            return made;
        });

        frames.Start();

        // The screen as it was copied, before it is scaled down: thirteen megabytes on the VM's
        // display and one per frame, so it is handed round rather than made each time.
        byte[]? surface = null;

        var previous = seed;
        var written = 0;
        var kept = 0;
        var retakes = new Retakes<GifFrame>(
            frames,
            plan.FrameInterval,
            () => RetakeGifFrameAsync(byHand, plan, follow, frames.Elapsed));

        while (written < GifRecordingPlan.MaximumFrames)
        {
            GifFrame current;

            if (await frames.NextAsync(plan.FrameInterval) is { } timed)
            {
                kept++;
                (current, surface) = await ToGifFrameAsync(timed, plan, crop, follow, surface);
            }
            else if (frames.IsFinished)
            {
                break;
            }
            else if (retakes.Poll(kept) is { } copied)
            {
                // The compositor has delivered nothing at all and this recording would
                // otherwise be the seed alone: see Retakes.
                current = copied;
            }
            else
            {
                // Nothing arrived within a frame's worth of waiting, which is what a still
                // screen looks like. A GIF says how long each frame was shown, so waiting
                // is the whole of the answer — the delay on the frame already held grows.
                continue;
            }

            if (previous is not null)
            {
                await WriteGifFrameAsync(encoder, previous, timing.Next(current.Timestamp - previous.Timestamp), written, plan);
                written++;
            }

            previous = current;
        }

        if (previous is null)
        {
            throw new InvalidOperationException("The recording stopped before Windows delivered a frame.");
        }

        if (written < GifRecordingPlan.MaximumFrames)
        {
            // The last frame has nothing after it to be measured against, so it is
            // shown for one frame of the rate the recording was taken at.
            await WriteGifFrameAsync(encoder, previous, timing.Next(plan.FrameInterval), written, plan);
            written++;
        }

        await encoder.FlushAsync();
        return new RecordingResult(path, frames.Elapsed, written, frames.Dropped);
    }

    private IDirect3DDevice Device() => _device ??= GraphicsCaptureService.CreateDirect3DDevice("a recording");

    /// <summary>
    /// What the item looks like at the moment recording starts, or null when it could not
    /// be taken.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A running capture session delivers a frame when the content changes and at no other
    /// time. <see cref="Mp4Frames"/> answers a still screen with the frame before it, which
    /// is no answer at all until a first frame has arrived — and nothing guarantees one
    /// does. The recording panel is held out of the capture with
    /// <c>WDA_EXCLUDEFROMCAPTURE</c>, so its own ticking clock is not a change; the region
    /// border is drawn once and then stands still. A person who starts a recording and
    /// then keeps their hands off the desk therefore changes nothing at all, the encoder
    /// is handed no sample for the whole recording, the sink ends with
    /// <c>MF_E_SINK_NO_SAMPLES_PROCESSED</c>, and <see cref="Discard"/> removes the file.
    /// Fifteen seconds of a still desktop produced no recording and no error anyone could
    /// act on — only "0 frames captured, 0 repeated".
    /// </para>
    /// <para>
    /// Opening a session is the thing that delivers unconditionally: it hands over what is
    /// there rather than waiting for it to change, which is how every screenshot is taken.
    /// So one is opened here for a single frame, before the recording's own session
    /// exists, and that frame is what the recording repeats until the screen moves.
    /// </para>
    /// <para>
    /// Best effort. A seed that cannot be taken leaves the recording exactly as it was, so
    /// this can only help; it is worth a line in the log rather than a failure.
    /// </para>
    /// </remarks>
    private async Task<(int Width, int Height, byte[] Pixels)?> SeedPixelsAsync(GraphicsCaptureItem item)
    {
        try
        {
            // With the pointer, as the recording itself is taken: a first frame missing
            // the cursor that every later frame carries would flicker at the cut.
            return await GraphicsCaptureService.CaptureItemAsync(Device(), item, includeCursor: true);
        }
        catch (Exception exception)
        {
            DiagnosticLog.Write("Could not take the recording's first frame in advance", exception);
            return null;
        }
    }

    /// <summary>
    /// The seed taken again mid-recording, for a <em>window</em> recording whose own session
    /// never delivers a frame. <see cref="Retakes"/> decides whether one of these is wanted;
    /// a display's goes through <see cref="ScreenCopyInto"/> instead.
    /// </summary>
    /// <remarks>
    /// No crop, unlike the seed: a retake hands back the rectangle the recording wants
    /// already, a window's being the window's own item, which <paramref name="follow"/>
    /// trims.
    /// </remarks>
    private static async Task<LentBuffer?> RetakeAsync(
        FrameBuffers buffers,
        Func<Task<(int Width, int Height, byte[] Pixels)?>> byHand,
        WindowRecordingArea? follow)
    {
        try
        {
            return SeedBuffer(buffers, await byHand(), crop: null, follow);
        }
        catch (Exception exception)
        {
            // Traced rather than written: this runs several times a second, and the count
            // that matters is in the line the recording ends with. A failed retake leaves
            // the previous frame in place, which is what the recording would have had
            // anyway.
            //
            // With the code, because the message is in the machine's own language and a
            // report of one arrived in Chinese: 0x8001010E named the fault in a way that
            // "應用程式所呼叫了整理給不同執行緒的介面" needed translating to.
            DiagnosticLog.Trace("a frame taken by hand failed", exception);
            return null;
        }
    }

    /// <summary>
    /// The same again for the GIF path, stamped with the moment it was taken rather than
    /// with the start of the recording.
    /// </summary>
    private static async Task<GifFrame?> RetakeGifFrameAsync(
        Func<Task<(int Width, int Height, byte[] Pixels)?>> byHand,
        GifRecordingPlan plan,
        WindowRecordingArea? follow,
        TimeSpan at)
    {
        try
        {
            return SeedGifFrame(await byHand(), plan, crop: null, follow) is { } frame
                ? frame with { Timestamp = at }
                : null;
        }
        catch (Exception exception)
        {
            DiagnosticLog.Trace("a GIF frame taken by hand failed", exception);
            return null;
        }
    }

    /// <summary>
    /// Which rectangle of the virtual desktop a by-hand frame of this recording is, or null
    /// when the display has gone or is no longer the shape the recording was opened at.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The size check is not defensive tidiness: everything downstream — the stride the
    /// encoder was promised — is in the item's pixels, so a frame of a different shape would
    /// be written as a torn picture rather than refused. The display can only change shape by
    /// changing mode mid-recording, and one still frame is the better answer to that. It is
    /// checked against the display rather than against what came back, because a blit is
    /// given the rectangle it is to fill and returns that size whether or not the screen
    /// still reaches it — off the edge it reads black, which is a torn picture that no
    /// comparison downstream would catch.
    /// </para>
    /// <para>
    /// <paramref name="crop"/> is applied by the blit rather than after it, which is the
    /// whole of why it is passed this far down. The first version copied the entire virtual
    /// desktop and cut the region out of it afterwards, so a region recording paid for the
    /// whole screen three times over — one blit, one crop to the display, one crop to the
    /// region — several times a second. Measured on the VM, a 864x744 recording: the copy
    /// went from 40.8ms to 22.0ms at the median and the recording from 11.4 frames a second
    /// taken by hand to 15.9.
    /// </para>
    /// <para>
    /// What is left is not the cadence. Asking for them faster was measured and is worse:
    /// dropping <see cref="RetakeCadence.FastestUseful"/> from 33ms to 8ms gave 13.5 frames a
    /// second, not more, and pushed the median copy to 23.9ms and the ninth decile from
    /// 35.3ms to 49.8ms — copies started closer together only get in each other's way.
    /// </para>
    /// </remarks>
    private static (int X, int Y, int Width, int Height)? CopyRectangle(
        nint monitorHandle, SizeInt32 size, RecordedArea? crop)
    {
        if (MonitorBounds(monitorHandle) is not { } bounds)
        {
            DiagnosticLog.Trace("a frame taken by hand failed: the display is no longer attached");
            return null;
        }

        if (bounds.Width != size.Width || bounds.Height != size.Height)
        {
            DiagnosticLog.Trace(
                $"a frame taken by hand was skipped: the display is now {bounds.Width}x{bounds.Height},"
                    + $" not the {size.Width}x{size.Height} the recording is being written at");
            return null;
        }

        // The crop is in the item's pixels, which start at the display's top-left corner;
        // the blit is in the virtual desktop's, which start wherever the display sits.
        return (
            (int)bounds.X + (crop?.Left ?? 0),
            (int)bounds.Y + (crop?.Top ?? 0),
            crop?.Width ?? size.Width,
            crop?.Height ?? size.Height);
    }

    /// <summary>
    /// A display's by-hand frame as the buffer the MP4 encoder reads, taken straight into
    /// the pool's buffer and in the order the encoder wants it.
    /// </summary>
    /// <remarks>
    /// Where <see cref="ScreenCopy"/> allocates a frame, copies the screen into it and then
    /// flips it into a second one, this does none of the three: GDI is asked for a bottom-up
    /// bitmap and copies it into the buffer the sample will be made from. That is the whole
    /// of a retake's allocation gone, and a starved recording takes twenty a second. The GIF
    /// path still goes the other way round, because a GIF frame is kept as its own pixels
    /// rather than handed to an encoder and released.
    /// </remarks>
    private static LentBuffer? ScreenCopyInto(
        FrameBuffers buffers, nint monitorHandle, SizeInt32 size, RecordedArea? crop)
    {
        try
        {
            if (CopyRectangle(monitorHandle, size, crop) is not { } at)
            {
                return null;
            }

            var screen = new NativeScreenCaptureService();
            return buffers.Lend(
                at.Width,
                at.Height,
                destination => screen.CaptureRectangleBottomUp(
                    at.X, at.Y, at.Width, at.Height, includeCursor: true, destination));
        }
        catch (Exception exception)
        {
            DiagnosticLog.Trace("a frame taken by hand failed", exception);
            return null;
        }
    }

    /// <summary>
    /// The same frame as pixels the caller keeps, for the GIF path.
    /// </summary>
    private static (int Width, int Height, byte[] Pixels)? ScreenCopy(
        nint monitorHandle, SizeInt32 size, RecordedArea? crop)
    {
        try
        {
            if (CopyRectangle(monitorHandle, size, crop) is not { } at)
            {
                return null;
            }

            var cut = new NativeScreenCaptureService().CaptureRectangle(
                at.X, at.Y, at.Width, at.Height, includeCursor: true);

            return (cut.Width, cut.Height, cut.BgraPixels);
        }
        catch (Exception exception)
        {
            DiagnosticLog.Trace("a frame taken by hand failed", exception);
            return null;
        }
    }

    /// <summary>Where <paramref name="monitorHandle"/> sits in virtual-screen pixels.</summary>
    private static CaptureRegion? MonitorBounds(nint monitorHandle)
    {
        var displays = MonitorEnumerator.Enumerate();

        foreach (var (deviceName, handle) in displays.Handles)
        {
            if (handle != monitorHandle)
            {
                continue;
            }

            foreach (var monitor in displays.Layout.Monitors)
            {
                if (monitor.DeviceName == deviceName)
                {
                    return monitor.Bounds;
                }
            }
        }

        return null;
    }

    /// <summary>
    /// The seed as the buffer the MP4 encoder reads, sized to what the stream was told.
    /// </summary>
    private static LentBuffer? SeedBuffer(
        FrameBuffers buffers,
        (int Width, int Height, byte[] Pixels)? seed,
        RecordedArea? crop,
        WindowRecordingArea? follow)
    {
        if (seed is not { } taken)
        {
            return null;
        }

        var (width, height, pixels) = taken;

        // The content size is the whole frame: nothing resized under a session that lived
        // for one frame.
        return follow is { } area
            ? FitIn(
                buffers,
                width,
                height,
                pixels,
                pixels.Length,
                new SizeInt32 { Width = width, Height = height },
                area)
            : crop is { } cropper
                ? CutOut(buffers, width, height, pixels, pixels.Length, cropper)
                : buffers.Lend(width, height, pixels);
    }

    /// <summary>
    /// The seed as the GIF's first frame, at time zero.
    /// </summary>
    /// <remarks>
    /// A GIF says how long each frame was on screen, so a recording of something that
    /// never moves is correctly one frame with a long delay — which is what this makes it,
    /// where before it was the "stopped before Windows delivered a frame" failure.
    /// </remarks>
    private static GifFrame? SeedGifFrame(
        (int Width, int Height, byte[] Pixels)? seed,
        GifRecordingPlan plan,
        RecordedArea? crop,
        WindowRecordingArea? follow)
    {
        if (seed is not { } taken)
        {
            return null;
        }

        var (width, height, pixels) = taken;

        if (follow is { } area)
        {
            pixels = area.Fit(width, height, pixels, width, height);
            width = area.Width;
            height = area.Height;
        }
        else if (crop is { } cropper)
        {
            (width, height, pixels) = FrameTransforms.Crop(width, height, pixels, cropper.AsRegion);
        }

        return new GifFrame(FrameScaler.Downscale(pixels, width, height, plan.Width, plan.Height), TimeSpan.Zero);
    }

    /// <summary>
    /// Describes the frames as they are handed over: uncompressed BGRA, the size of
    /// what is actually put in each sample — the whole item, or the crop of it. Scaling
    /// to the encoded size is the transcoder's job, and claiming a size the samples do
    /// not have would corrupt every frame.
    /// </summary>
    private static MediaStreamSource BuildSource(int width, int height, bool withAudio)
    {
        var properties = VideoEncodingProperties.CreateUncompressed(
            MediaEncodingSubtypes.Bgra8,
            (uint)width,
            (uint)height);

        var video = new VideoStreamDescriptor(properties);

        // With no audio track the descriptor is left out entirely rather than added and
        // starved: a stream nothing ever writes to leaves the file waiting for samples
        // that never come.
        var source = withAudio
            ? new MediaStreamSource(video, new AudioStreamDescriptor(AudioEncodingProperties.CreatePcm(
                (uint)AudioPlan.SampleRate,
                (uint)AudioPlan.Channels,
                (uint)AudioPlan.BitsPerSample)))
            : new MediaStreamSource(video);

        // A live source: buffering ahead would mean the recording lagged what is
        // on screen, and there is nothing to buffer ahead of anyway.
        source.BufferTime = TimeSpan.Zero;
        return source;
    }

    /// <remarks>
    /// Built from a stock profile and then overridden, because a profile carries far
    /// more than the four values below — container, codec, profile level — and
    /// assembling one field by field means owning every default it has.
    /// </remarks>
    private static MediaEncodingProfile BuildProfile(RecordingPlan plan, bool withAudio)
    {
        var profile = MediaEncodingProfile.CreateMp4(VideoEncodingQuality.HD1080p);

        // A recording with no sound gets no audio stream at all: one nothing ever writes
        // to would leave the file waiting for samples that never come. Null-forgiving
        // because the projection does not admit that dropping the stream is allowed,
        // which it is and which is the documented way to do it.
        profile.Audio = withAudio
            ? AudioEncodingProperties.CreateAac(
                (uint)AudioPlan.SampleRate,
                (uint)AudioPlan.Channels,
                AudioPlan.Bitrate)
            : null!;

        profile.Video.Width = (uint)plan.Width;
        profile.Video.Height = (uint)plan.Height;
        profile.Video.Bitrate = plan.Bitrate;
        profile.Video.FrameRate.Numerator = (uint)plan.FrameRate;
        profile.Video.FrameRate.Denominator = 1;
        return profile;
    }

    /// <summary>
    /// The rectangle of the item a recording keeps, or null when it keeps all of it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Null rather than the whole item, because the difference is not cosmetic: with no
    /// crop the MP4 path hands the compositor's texture straight to the encoder and the
    /// pixels never touch the CPU, while a crop has to copy every frame down, cut the
    /// rectangle out and hand back a buffer. That is what recording part of a display
    /// costs, and it is only paid when part of one was asked for.
    /// </para>
    /// <para>
    /// The rectangle comes back even-sided and inside the item, for the reason
    /// <see cref="RecordingPlan"/> gives: H.264 stores colour at half resolution in each
    /// direction, and the encoder refuses a profile with an odd dimension. Rounding the
    /// source rather than only the profile keeps the two agreeing, which is what stops
    /// the transcoder scaling a 401-pixel crop into a 400-pixel video.
    /// </para>
    /// </remarks>
    private static RecordedArea? CropperOrNull(SizeInt32 size, CaptureRegion? region)
    {
        if (region is not { } wanted)
        {
            return null;
        }

        var inside = wanted.Intersect(new CaptureRegion(0, 0, size.Width, size.Height));
        if (inside.IsEmpty)
        {
            throw new InvalidOperationException("That region is not on the display being recorded.");
        }

        var left = (int)Math.Floor(inside.X);
        var top = (int)Math.Floor(inside.Y);
        var width = Math.Max(2, (int)Math.Floor(inside.Right) - left);
        var height = Math.Max(2, (int)Math.Floor(inside.Bottom) - top);
        width -= width % 2;
        height -= height % 2;

        // Rounding a one-pixel sliver up to the two the encoder needs can push it off the
        // edge it was clamped to, so the corner gives way rather than the size: the size
        // is what the stream was told, and a sample short of it is a corrupt frame.
        left = Math.Max(0, Math.Min(left, size.Width - width));
        top = Math.Max(0, Math.Min(top, size.Height - height));

        return left == 0 && top == 0 && width == size.Width && height == size.Height
            ? null
            : new RecordedArea(left, top, width, height);
    }

    /// <summary>
    /// Copies one captured frame down to the CPU, cuts the recorded rectangle out of it,
    /// and hands back a buffer the encoder can take a sample from.
    /// </summary>
    /// <remarks>
    /// A frame the rectangle no longer fits in — the display's resolution changed under
    /// the recording — is refused rather than cropped short. The stream declared a size
    /// once and cannot take a smaller sample; the caller turns the refusal into the end
    /// of the file, which keeps what was recorded up to that point.
    /// </remarks>
    private static async Task<LentBuffer> CropToBufferAsync(
        FrameBuffers buffers, Direct3D11CaptureFrame frame, RecordedArea crop)
    {
        using (frame)
        {
            using var bitmap = await SoftwareBitmap.CreateCopyFromSurfaceAsync(frame.Surface);

            if (bitmap.PixelWidth < crop.Left + crop.Width || bitmap.PixelHeight < crop.Top + crop.Height)
            {
                throw new InvalidOperationException("The display changed size under the recording.");
            }

            var length = checked(bitmap.PixelWidth * bitmap.PixelHeight * 4);
            var pixels = ArrayPool<byte>.Shared.Rent(length);
            try
            {
                bitmap.CopyToBuffer(pixels.AsBuffer(0, length));
                return CutOut(buffers, bitmap.PixelWidth, bitmap.PixelHeight, pixels, length, crop);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(pixels);
            }
        }
    }

    /// <summary>
    /// The crop, as the buffer the encoder reads, out of a whole frame already in memory.
    /// </summary>
    /// <remarks>
    /// Split out of the method above because it is where the spans are: a
    /// <see cref="Span{T}"/> cannot be held across an <c>await</c>, and nothing here has
    /// one to wait for.
    /// </remarks>
    private static LentBuffer CutOut(
        FrameBuffers buffers, int frameWidth, int frameHeight, byte[] pixels, int length, RecordedArea crop)
    {
        var cropped = ArrayPool<byte>.Shared.Rent(checked(crop.Width * crop.Height * 4));
        try
        {
            FrameTransforms.CropInto(
                frameWidth,
                frameHeight,
                pixels.AsSpan(0, length),
                crop.AsRegion,
                cropped.AsSpan(0, crop.Width * crop.Height * 4));

            return buffers.Lend(crop.Width, crop.Height, cropped.AsSpan(0, crop.Width * crop.Height * 4));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(cropped);
        }
    }

    /// <summary>
    /// Copies one captured frame down to the CPU and fits the pinned rectangle of a
    /// followed window into a buffer of the size the encoder was promised.
    /// </summary>
    /// <remarks>
    /// The content size is read off the frame before anything is copied, because it is
    /// what says how much of the pool's buffer is this delivery. They differ from the
    /// moment the window is resized, and reading the difference as pixels would keep the
    /// picture from before the resize in every frame after it.
    /// </remarks>
    private static async Task<LentBuffer> FitToBufferAsync(
        FrameBuffers buffers, Direct3D11CaptureFrame frame, WindowRecordingArea area)
    {
        using (frame)
        {
            var content = frame.ContentSize;
            using var bitmap = await SoftwareBitmap.CreateCopyFromSurfaceAsync(frame.Surface);

            var length = checked(bitmap.PixelWidth * bitmap.PixelHeight * 4);
            var pixels = ArrayPool<byte>.Shared.Rent(length);
            try
            {
                bitmap.CopyToBuffer(pixels.AsBuffer(0, length));
                return FitIn(buffers, bitmap.PixelWidth, bitmap.PixelHeight, pixels, length, content, area);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(pixels);
            }
        }
    }

    /// <summary>
    /// The pinned rectangle, as the buffer the encoder reads, out of a whole frame already
    /// in memory. Split out for the reason <see cref="CutOut"/> is.
    /// </summary>
    private static LentBuffer FitIn(
        FrameBuffers buffers,
        int frameWidth,
        int frameHeight,
        byte[] pixels,
        int length,
        SizeInt32 content,
        WindowRecordingArea area)
    {
        var fitted = ArrayPool<byte>.Shared.Rent(checked(area.Width * area.Height * 4));
        try
        {
            area.FitInto(
                frameWidth,
                frameHeight,
                pixels.AsSpan(0, length),
                content.Width,
                content.Height,
                fitted.AsSpan(0, area.Width * area.Height * 4));

            return buffers.Lend(area.Width, area.Height, fitted.AsSpan(0, area.Width * area.Height * 4));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(fitted);
        }
    }

    /// <summary>
    /// The buffers a recording hands the encoder, lent out and taken back rather than
    /// allocated one per frame.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A frame of a 2038x1588 display is 12.9MB, a hundred and fifty times the 85KB at
    /// which an allocation goes to the large object heap, so every one of these is a large
    /// object. A recording whose compositor never delivers takes its own frames several
    /// times a second and repeats them in between: measured on the VM, a starved minute
    /// churned about a thousand of them and the process settled at 845-994MB of private
    /// bytes against a 65MB idle. Nothing at the collector's end reaches that — asking for
    /// a compacting large object collection measured three times worse, see
    /// <c>CaptureController.CollectWhenIdle</c>. The only answer is to stop allocating
    /// them.
    /// </para>
    /// <para>
    /// Every frame of a recording is the same size, so the free list is a stack of arrays
    /// of the one length this was first asked for. A different length — which nothing on
    /// this path produces — is allocated and not taken back rather than being made a
    /// second pool nobody measured.
    /// </para>
    /// </remarks>
    private sealed class FrameBuffers : IDisposable
    {
        /// <summary>
        /// Room for the frame in the encoder, the one being repeated and the one being
        /// taken, and one spare. Beyond that something is holding samples the pipeline
        /// said it had finished with, and hoarding would hide it rather than fix it.
        /// </summary>
        private const int MostKept = 4;

        private readonly object _gate = new();
        private readonly Stack<byte[]> _free = new();

        /// <summary>The one length this pool keeps, fixed by the first loan.</summary>
        private int _length;

        /// <summary>Whether the recording this belongs to has finished. See <see cref="Dispose"/>.</summary>
        private bool _closed;

        /// <summary>
        /// How many buffers were actually allocated, against how many frames were lent
        /// one. Reported at the end of a recording, because the gap between them is the
        /// difference between a pool that is working and one whose buffers never come
        /// back, and nothing else tells those two apart from outside. Coming back depends
        /// on the pipeline raising <see cref="MediaStreamSample.Processed"/>, which is a
        /// promise made by something that is not this code.
        /// </summary>
        public int Allocated { get; private set; }

        /// <inheritdoc cref="Allocated"/>
        public int Lent { get; private set; }

        /// <summary>
        /// What those allocations weigh. Four frames is 52MB on a full display, and a
        /// recording that settled at 845MB against one that settled at 2691MB differs by
        /// this and by what the collector then did with it — neither of which a count of
        /// buffers alone tells anybody reading the log.
        /// </summary>
        public long AllocatedBytes => (long)Allocated * _length;

        /// <summary>
        /// Turns a top-down BGRA frame into the buffer the encoder reads, which is
        /// bottom-up.
        /// </summary>
        /// <remarks>
        /// Media Foundation reads an uncompressed RGB type from the bottom row up, and a
        /// <see cref="SoftwareBitmap"/> copied down from a capture surface is top-down, so
        /// every recording that went through main memory — a crop, and a followed window —
        /// came out upside down. A full-screen one did not: handing over the Direct3D
        /// texture instead carries its orientation with it.
        ///
        /// Declaring a negative <c>MF_MT_DEFAULT_STRIDE</c> on the stream is what the
        /// format offers for saying "this one is top-down", and it was tried first. It
        /// changed nothing — the properties bag on <see cref="VideoEncodingProperties"/>
        /// did not reach the media type, or did not reach it as the UINT32 the attribute
        /// is — and a declaration nothing reads is worse than no declaration. Rewriting
        /// the rows is the thing that can be seen to work, and it costs one pass over a
        /// buffer that has already been copied twice by the time it gets here.
        ///
        /// The flip and the loan are one step because the flip is the last thing done to
        /// every frame on every buffer path, which makes this the single place a frame
        /// becomes something the encoder holds.
        /// </remarks>
        public LentBuffer Lend(int width, int height, ReadOnlySpan<byte> topDownPixels)
        {
            var length = checked(width * height * 4);
            var pixels = Rent(length);

            FrameTransforms.FlipVerticalInto(width, height, topDownPixels, pixels.AsSpan(0, length));

            return new LentBuffer(this, pixels, pixels.AsBuffer(0, length));
        }

        /// <summary>
        /// A buffer for <paramref name="fill"/> to write, already in the order the encoder
        /// reads, so that nothing has to exist in the other order first.
        /// </summary>
        /// <remarks>
        /// The by-hand path's copy comes out of GDI and can be asked for bottom-up, so it
        /// can be written where the encoder will read it and be neither allocated nor
        /// flipped. That is the second frame of large object heap a starved recording used
        /// to spend per frame; the first was the flip's answer, which is what this pool is
        /// for. See <c>NativeScreenCaptureService.CaptureRectangleBottomUp</c>.
        /// </remarks>
        public LentBuffer Lend(int width, int height, Action<byte[]> fill)
        {
            var length = checked(width * height * 4);
            var pixels = Rent(length);

            fill(pixels);

            return new LentBuffer(this, pixels, pixels.AsBuffer(0, length));
        }

        /// <summary>Takes a buffer back once nothing holds it. See <see cref="LentBuffer"/>.</summary>
        public void Take(byte[] pixels)
        {
            lock (_gate)
            {
                if (!_closed && pixels.Length == _length && _free.Count < MostKept)
                {
                    _free.Push(pixels);
                }
            }
        }

        /// <summary>
        /// Lets go of every buffer at the end of the recording that sized them.
        /// </summary>
        /// <remarks>
        /// Four frames is 52MB on a full display, and a pool that has nothing to lend is
        /// still reachable for as long as the recording's own objects are — the sample
        /// request handler holds them, and the pipeline holds that. Measured: a minute of
        /// recording left 92MB of large object heap alive a minute and a half after it
        /// finished, being every buffer the pool had allocated, which no collection could
        /// touch because all of them were still reached from here.
        ///
        /// A buffer handed back after this is dropped rather than kept, because a sample
        /// the pipeline has not finished with outlives the recording and would otherwise
        /// refill a pool nobody will lend from again.
        /// </remarks>
        public void Dispose()
        {
            lock (_gate)
            {
                _closed = true;
                _free.Clear();
            }
        }

        private byte[] Rent(int length)
        {
            lock (_gate)
            {
                Lent++;
                if (_length == 0)
                {
                    _length = length;
                }

                if (length == _length && _free.TryPop(out var free))
                {
                    return free;
                }

                Allocated++;

                // Exactly the length asked for rather than at least it, because that is
                // what makes a returned buffer recognisable as this pool's and what lets
                // the whole array be the IBuffer.
                return new byte[length];
            }
        }
    }

    /// <summary>
    /// One frame's pixels on loan from <see cref="FrameBuffers"/>, counted so that the
    /// buffer goes back only when nothing can still read it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Counted rather than owned outright because one buffer backs many samples: a still
    /// screen is answered by handing the last frame over again, so the buffer under
    /// <see cref="Mp4Frames"/>'s repeatable frame can be in several samples at once as
    /// well as in the slot. Reusing it while any of them is still in the pipeline would
    /// write the next frame over a frame being encoded, which is a tear rather than a
    /// crash and would not show up until someone watched the file.
    /// </para>
    /// <para>
    /// A loan starts at one, which is the caller's, and is handed on to the slot that
    /// keeps it. <see cref="MediaStreamSample.Processed"/> is what releases a sample's
    /// count; a sample the pipeline abandons without raising it simply keeps its buffer
    /// out of the pool for good, which is what every frame did before this existed.
    /// </para>
    /// </remarks>
    private sealed class LentBuffer(FrameBuffers pool, byte[] pixels, IBuffer buffer)
    {
        private int _holders = 1;

        public IBuffer Buffer => buffer;

        public void Hold() => Interlocked.Increment(ref _holders);

        public void Release()
        {
            if (Interlocked.Decrement(ref _holders) == 0)
            {
                pool.Take(pixels);
            }
        }
    }

    /// <summary>
    /// Copies one captured frame down to the CPU, cuts the recorded rectangle out of it
    /// if there is one, and shrinks it to the size the GIF is being written at.
    /// </summary>
    /// <returns>
    /// The frame, and the buffer the screen was copied into for the next one to use — or
    /// null when a recording at its own size keeps that buffer as its frame.
    /// </returns>
    private static async Task<(GifFrame Frame, byte[]? Surface)> ToGifFrameAsync(
        TimedFrame timed,
        GifRecordingPlan plan,
        RecordedArea? crop,
        WindowRecordingArea? follow,
        byte[]? surface)
    {
        using (timed.Frame)
        {
            // Before the copy: the frame says how much of the surface is this delivery
            // rather than the one before it, and the surface outlives neither.
            var content = timed.Frame.ContentSize;
            using var bitmap = await SoftwareBitmap.CreateCopyFromSurfaceAsync(timed.Frame.Surface);

            var size = checked(bitmap.PixelWidth * bitmap.PixelHeight * 4);
            var copied = surface?.Length == size ? surface : new byte[size];
            bitmap.CopyToBuffer(copied.AsBuffer());

            var pixels = copied;
            var width = bitmap.PixelWidth;
            var height = bitmap.PixelHeight;
            if (follow is { } area)
            {
                pixels = area.Fit(width, height, pixels, content.Width, content.Height);
                width = area.Width;
                height = area.Height;
            }
            else if (crop is { } cropper)
            {
                (width, height, pixels) = FrameTransforms.Crop(width, height, pixels, cropper.AsRegion);
            }

            var scaled = FrameScaler.Downscale(pixels, width, height, plan.Width, plan.Height);
            return (
                new GifFrame(scaled, timed.Timestamp),
                ReferenceEquals(scaled, copied) ? null : copied);
        }
    }

    private static async Task WriteGifFrameAsync(
        BitmapEncoder encoder,
        GifFrame frame,
        int delay,
        int index,
        GifRecordingPlan plan)
    {
        if (index > 0)
        {
            // The encoder starts on a frame of its own, so this moves on only once
            // there is something already written to move on from.
            await encoder.GoToNextFrameAsync();
        }

        encoder.SetPixelData(
            BitmapPixelFormat.Bgra8,

            // The captured alpha byte is undefined, as it is everywhere else macshot
            // encodes a capture, and honouring it would punch holes in the GIF.
            BitmapAlphaMode.Ignore,
            (uint)plan.Width,
            (uint)plan.Height,
            Dpi,
            Dpi,
            frame.Pixels);

        await encoder.BitmapProperties.SetPropertiesAsync(new BitmapPropertySet
        {
            { "/grctlext/Delay", new BitmapTypedValue((ushort)delay, PropertyType.UInt16) },
        });
    }

    /// <summary>
    /// Marks the GIF as looping forever.
    /// </summary>
    /// <remarks>
    /// A GIF plays once unless a Netscape application extension says otherwise. The
    /// block is the same one every encoder writes: the application name, then a
    /// sub-block of a loop count of zero, which means without end.
    /// </remarks>
    private static async Task SetLoopingAsync(BitmapEncoder encoder)
    {
        await encoder.BitmapContainerProperties.SetPropertiesAsync(new BitmapPropertySet
        {
            {
                "/appext/application",
                new BitmapTypedValue(Encoding.ASCII.GetBytes("NETSCAPE2.0"), PropertyType.UInt8Array)
            },
            {
                "/appext/data",
                new BitmapTypedValue(new byte[] { 3, 1, 0, 0 }, PropertyType.UInt8Array)
            },
        });
    }

    private static async Task<IRandomAccessStream> OpenForWritingAsync(string path)
    {
        var directory = Path.GetDirectoryName(path);
        if (string.IsNullOrEmpty(directory))
        {
            throw new ArgumentException("A recording needs a full path to write to.", nameof(path));
        }

        Directory.CreateDirectory(directory);
        var folder = await StorageFolder.GetFolderFromPathAsync(directory);
        var file = await folder.CreateFileAsync(Path.GetFileName(path), CreationCollisionOption.ReplaceExisting);
        return await file.OpenAsync(FileAccessMode.ReadWrite);
    }

    /// <summary>
    /// Removes the file a failed recording was being written to.
    /// </summary>
    /// <remarks>
    /// Best effort: the caller is already on its way out with the reason the recording
    /// failed, and replacing that with "and the file could not be deleted either" would
    /// report the smaller of the two problems.
    /// </remarks>
    private static void Discard(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            DiagnosticLog.Write($"Could not remove the failed recording at '{path}'", exception);
        }
    }

    /// <summary>
    /// The part of a display a recording keeps, in that display's own pixels.
    /// </summary>
    /// <remarks>
    /// Whole pixels rather than a <see cref="CaptureRegion"/>, because everything
    /// downstream of it is counted in them: the encoder is told a width and a height,
    /// the buffer is that many bytes, and a rectangle that could be half a pixel wide
    /// would only be rounded again at each of those.
    /// </remarks>
    private readonly record struct RecordedArea(int Left, int Top, int Width, int Height)
    {
        public CaptureRegion AsRegion => new(Left, Top, Width, Height);
    }

    /// <summary>
    /// Makes <paramref name="stream"/> the one <see cref="SetPaused"/> talks to, until
    /// the returned scope is disposed. Both recording paths take one.
    /// </summary>
    private IDisposable Holding(FrameStream stream)
    {
        lock (_pauseGate)
        {
            _running = stream;
        }

        return new HeldStream(this, stream);
    }

    private sealed class HeldStream(ScreenRecorder owner, FrameStream stream) : IDisposable
    {
        public void Dispose()
        {
            lock (owner._pauseGate)
            {
                // Only if it is still ours. A recording started before this one finished
                // tidying up would otherwise have its stream cleared out from under it.
                if (ReferenceEquals(owner._running, stream))
                {
                    owner._running = null;
                }
            }
        }
    }

    /// <summary>
    /// The fallback for a recording whose capture session never delivers a frame: frames
    /// taken one whole session at a time, the way a screenshot is taken.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <see cref="RetakeCadence"/> holds the reasoning about <em>when</em>; this is the part
    /// that needs a capture. Both recording paths use it, because both otherwise end as one
    /// still picture on a machine whose compositor never delivers.
    /// </para>
    /// <para>
    /// Whether it works is the machine's answer, not ours. On the VM a one-shot session
    /// opened while the recording's own is running delivers in about 92ms — 109 frames over
    /// an 18-second recording. On the Windows 10 machine this was written for, the first two
    /// versions of it never ran at all: both took their frame through the recording's own
    /// capture item, from the thread the encoder asks for samples on, and that item is not
    /// agile there. Three <c>RPC_E_WRONG_THREAD</c> in a fifth of a second retired the
    /// fallback, and reported identically to a platform that had refused.
    /// </para>
    /// <para>
    /// Nothing here is awaited by the caller: a capture costs a whole session, and one that
    /// is going to time out would spend two seconds of the encoder's own loop doing it.
    /// Started and collected later, a doomed retake costs the recording nothing and a
    /// working one does not halve its sample rate.
    /// </para>
    /// </remarks>
    private sealed class Retakes<T>(FrameStream frames, TimeSpan frameInterval, Func<Task<T?>> take)
        : IDisposable
        where T : class
    {
        /// <remarks>
        /// With no session behind the stream these are not a fallback but the recording, and
        /// the cadence drops everything it has for telling a working session from a dead one.
        /// </remarks>
        private readonly RetakeCadence _cadence = new(frameInterval, isOnlySource: !frames.HasSession);

        /// <summary>The capture in flight, or null when there is none.</summary>
        private Task<T?>? _running;

        /// <summary>
        /// Frames this produced. Zero wherever a session works, and every frame after the
        /// first where there is none.
        /// </summary>
        public int Count => _cadence.Taken;

        /// <summary>
        /// The frame an earlier call started, if it has arrived, and starts the next one.
        /// Answers null far more often than not: the compositor is working, it is not yet
        /// time, or the one in flight has not finished.
        /// </summary>
        /// <param name="kept">Frames the compositor has delivered so far.</param>
        public T? Poll(int kept)
        {
            if (_running is not { IsCompleted: true } finished)
            {
                if (_running is null)
                {
                    Begin(kept);
                }

                return null;
            }

            _running = null;

            var frame = finished.IsCompletedSuccessfully ? finished.Result : null;
            if (!finished.IsCompletedSuccessfully)
            {
                // Read so that it is not raised again on the finalizer thread. The captures
                // handed in here catch their own failures, so this is the case that does not
                // happen rather than the one that does.
                _ = finished.Exception;
            }

            _cadence.Record(frame is not null);
            Begin(kept);

            return frame;
        }

        private void Begin(int kept)
        {
            if (_cadence.ShouldTake(kept, frames.Elapsed, frames.IsPaused))
            {
                _running = take();
            }
        }

        /// <summary>
        /// Lets go of the capture in flight and of the one that produced the last frame.
        /// </summary>
        /// <remarks>
        /// A finished <see cref="Task{T}"/> keeps its result, and this one's result is a
        /// whole frame. Left here after the recording, it is a frame of large object heap
        /// held for as long as anything can still reach this — which, through the sample
        /// request handler the pipeline is subscribed to, is longer than the recording.
        /// </remarks>
        public void Dispose()
        {
            // Read so that a capture that failed after nobody was waiting for it is not
            // raised again on the finalizer thread.
            if (_running is { IsCompleted: true, IsCompletedSuccessfully: false } finished)
            {
                _ = finished.Exception;
            }

            _running = null;
        }
    }

    /// <summary>
    /// Turns a recording's frames into the samples the MP4 encoder asks for, and answers
    /// a request that arrives while the screen is standing still.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The compositor delivers a frame when the content changes and at no other time, so
    /// a recording of a window nobody is touching can go a minute without one. A sample
    /// request cannot be left waiting for that. Holding a deferral open is only supported
    /// while the app keeps saying so — <c>ReportSampleProgress</c>, roughly twice a second
    /// — and a request held silently across a still screen is one the pipeline gives up
    /// on. The recording then ends having delivered nothing, which is what
    /// <c>MF_E_SINK_NO_SAMPLES_PROCESSED</c> and a nought-byte file were: a window or a
    /// region that had not changed in the seconds after recording started.
    /// </para>
    /// <para>
    /// So a still screen is answered with the frame before it, timestamped now. That is
    /// also the only way the file comes out the length it was recorded for — a minute of a
    /// motionless window is a minute of video, not two frames a minute apart — and it
    /// costs the encoder almost nothing, because a frame identical to the last one is what
    /// interframe compression is for.
    /// </para>
    /// <para>
    /// "The frame before it" needs one to exist. Before the first arrives there is none,
    /// and that is the same failure over again — the one a desktop nobody is touching
    /// actually hits, because the panel is held out of the capture and so its clock is not
    /// a change either. So the recording starts already holding a frame it did not wait
    /// for: see <see cref="SeedPixelsAsync"/>.
    /// </para>
    /// <para>
    /// All of which assumes the compositor delivers <em>something</em> eventually. Where it
    /// never does, repeating is the whole recording, and <see cref="Retakes"/> is what stops
    /// that being a video of one photograph.
    /// </para>
    /// </remarks>
    private sealed class Mp4Frames(
        FrameBuffers buffers,
        FrameStream frames,
        RecordedArea? crop,
        WindowRecordingArea? follow,
        TimeSpan interval,
        LentBuffer? seed,
        Func<Task<LentBuffer?>> retake) : IDisposable
    {
        private readonly Retakes<LentBuffer> _retakes = new(frames, interval, retake);

        /// <summary>
        /// The last sample's pixels, for the buffer paths. An <see cref="IBuffer"/> is
        /// read-only to everything downstream, so handing the same one over again is free.
        /// </summary>
        /// <remarks>
        /// It starts as the seed <see cref="SeedPixelsAsync"/> took, which is what a
        /// recording repeats until the screen first moves — including the case where it
        /// never does. Even the full-screen path, which otherwise hands surfaces straight
        /// to the encoder, begins on a buffer: the first real frame replaces it.
        ///
        /// The slot counts as a holder of whatever is in it, so that a buffer being
        /// repeated is never handed back to the pool underneath the samples repeating it.
        /// Always replaced through <see cref="Keep"/>, which is what lets go of the one
        /// before.
        /// </remarks>
        private LentBuffer? _repeatable = seed;

        /// <summary>
        /// The last sample's texture, for the path that hands surfaces straight to the
        /// encoder. Held rather than disposed when the encoder is finished with it,
        /// because that is what makes it repeatable; it goes when the next frame takes
        /// its place, or when the recording ends.
        /// </summary>
        private Direct3D11CaptureFrame? _held;

        /// <summary>
        /// When the last sample handed over was taken, so that a repeat is only ever
        /// given a timestamp later than it.
        /// </summary>
        /// <remarks>
        /// The encoder is entitled to samples in increasing order and this is the one
        /// place two could arrive out of it. It is also what a held recording does with
        /// no further handling: pausing stops the clock, so every repeat during a pause
        /// asks for a timestamp that is not later than the last, is refused, and becomes
        /// a progress report instead — which is exactly the absence a pause is meant to
        /// leave in the file.
        /// </remarks>
        private TimeSpan _delivered = TimeSpan.MinValue;

        /// <summary>Frames the recording took from the compositor.</summary>
        public int Kept { get; private set; }

        /// <summary>Frames sent again because the screen had not changed.</summary>
        public int Repeated { get; private set; }

        /// <summary>
        /// Frames taken by hand: see <see cref="Retakes"/>.
        /// </summary>
        public int Retaken => _retakes.Count;

        /// <summary>What went wrong first, or null. See <see cref="Fail"/>.</summary>
        public Exception? Failure { get; private set; }

        /// <summary>
        /// When the encoder first asked for a sample, and when the first frame other than
        /// the seed arrived, on the recording's own clock. Null if it never happened.
        /// </summary>
        /// <remarks>
        /// A Windows 10 recording was reported to open on five still seconds, and its
        /// summary could not say why: an encoder that asked late, a first frame that came
        /// late, and a screen that simply did not move all logged the same line. Either of
        /// these near five seconds is the recording's fault; both near zero is not.
        /// </remarks>
        public TimeSpan? FirstAsked { get; private set; }

        /// <inheritdoc cref="FirstAsked"/>
        public TimeSpan? FirstFresh { get; private set; }

        /// <summary>
        /// The sample for <paramref name="request"/>, or null once the recording has
        /// stopped and everything captured has been handed over.
        /// </summary>
        public async Task<MediaStreamSample?> NextAsync(MediaStreamSourceSampleRequest request)
        {
            FirstAsked ??= frames.Elapsed;

            while (true)
            {
                if (await frames.NextAsync(interval) is { } timed)
                {
                    Kept++;
                    FirstFresh ??= timed.Timestamp;
                    return await KeepAsync(timed);
                }

                if (frames.IsFinished)
                {
                    // No sample is how a MediaStreamSource is told the stream is over,
                    // which is what finishes the file.
                    return null;
                }

                // A recording the compositor has abandoned repeats one frame for its whole
                // length unless something else refreshes what is being repeated. Not awaited:
                // see Retakes.
                if (_retakes.Poll(Kept) is { } byHand)
                {
                    FirstFresh ??= frames.Elapsed;
                    Keep(byHand);
                }

                if (Repeat() is { } again)
                {
                    return again;
                }

                // Nothing to send: either the compositor has not delivered its first
                // frame yet, or the recording is being held. Saying so every frame is
                // what keeps the request alive across it — the documented interval is
                // every 500ms, and this is well inside that.
                request.ReportSampleProgress(0);
            }
        }

        /// <summary>
        /// Records why a sample could not be made. The first one is kept rather than the
        /// last: everything after the first failure is a consequence of it.
        /// </summary>
        public void Fail(Exception exception) => Failure ??= exception;

        public void Dispose()
        {
            _held?.Dispose();
            _held = null;
            Keep(null);
            _retakes.Dispose();
        }

        private async Task<MediaStreamSample> KeepAsync(TimedFrame timed)
        {
            if (follow is { } area)
            {
                // Through main memory for the same reason a crop is, and for one more:
                // the window may not be the size it was, and only a fitted buffer is
                // still the size the stream was told.
                return Remember(await FitToBufferAsync(buffers, timed.Frame, area), timed.Timestamp);
            }

            if (crop is { } cropper)
            {
                // A copy rather than the texture: the encoder is being handed a rectangle
                // that does not exist on the GPU. The frame is finished with the moment
                // the pixels are in memory.
                return Remember(await CropToBufferAsync(buffers, timed.Frame, cropper), timed.Timestamp);
            }

            Keep(null);
            _held?.Dispose();
            _held = timed.Frame;

            return Surface(timed.Frame, timed.Timestamp);
        }

        private MediaStreamSample Remember(LentBuffer buffer, TimeSpan timestamp)
        {
            _held?.Dispose();
            _held = null;
            Keep(buffer);

            return Sample(buffer, timestamp);
        }

        /// <summary>
        /// Puts <paramref name="next"/> in the repeatable slot, letting go of whatever was
        /// there. The loan handed in is already counted for the slot, so this takes no
        /// count of its own — what it does is release the one the slot held before, which
        /// is the last thing standing between a buffer nothing repeats any more and the
        /// pool.
        /// </summary>
        private void Keep(LentBuffer? next)
        {
            _repeatable?.Release();
            _repeatable = next;
        }

        /// <summary>
        /// The last frame again, at now — or null when now is not later than the sample
        /// already handed over, which is the caller's cue to wait rather than send.
        /// </summary>
        private MediaStreamSample? Repeat()
        {
            var at = frames.Elapsed;
            if (at <= _delivered)
            {
                return null;
            }

            if (_repeatable is { } buffer)
            {
                Repeated++;
                return Sample(buffer, at);
            }

            if (_held is { } frame)
            {
                Repeated++;
                return Surface(frame, at);
            }

            return null;
        }

        /// <remarks>
        /// The duration is set for the reason the audio track has always set its own: an
        /// uncompressed sample without one leaves the encoder to work it out from the
        /// sample after, and the last sample of a recording has none. The picture had
        /// never set it.
        ///
        /// <see cref="MediaStreamSample.Processed"/> is the pipeline saying it has read
        /// the buffer, and so the only moment at which the pool may write over it. The
        /// count is taken before the sample exists rather than after, because nothing
        /// promises the event waits for this method to return.
        /// </remarks>
        private MediaStreamSample Sample(LentBuffer lent, TimeSpan timestamp)
        {
            _delivered = timestamp;

            lent.Hold();
            var sample = MediaStreamSample.CreateFromBuffer(lent.Buffer, timestamp);
            sample.Duration = interval;

            // Unsubscribed as it fires, so that a sample the pipeline holds on to does not
            // also hold the loan — and through it a whole frame — by way of this handler.
            // A recording makes thousands of these.
            void Done(MediaStreamSample handled, object _)
            {
                handled.Processed -= Done;
                lent.Release();
            }

            sample.Processed += Done;
            return sample;
        }

        private MediaStreamSample Surface(Direct3D11CaptureFrame frame, TimeSpan timestamp)
        {
            _delivered = timestamp;

            var sample = MediaStreamSample.CreateFromDirect3D11Surface(frame.Surface, timestamp);
            sample.Duration = interval;
            return sample;
        }
    }

    private sealed record TimedFrame(Direct3D11CaptureFrame Frame, TimeSpan Timestamp);

    private sealed record GifFrame(byte[] Pixels, TimeSpan Timestamp);

    /// <summary>
    /// One display's frames, at the rate asked for, in the order they arrived.
    /// </summary>
    /// <remarks>
    /// Shared by both formats because everything up to the encoder is the same
    /// problem: keep the compositor's frames in order, keep only the ones the rate
    /// calls for, and never leak the texture of one that was turned away.
    /// </remarks>
    private sealed class FrameStream : IRecordingClock, IDisposable
    {
        /// <summary>Both null for a stream with no session. See the constructors.</summary>
        private readonly Direct3D11CaptureFramePool? _pool;

        /// <inheritdoc cref="_pool"/>
        private readonly GraphicsCaptureSession? _session;
        private readonly Channel<TimedFrame> _frames;
        private readonly FrameCadence _cadence;
        private readonly Stopwatch _clock = new();

        // Written from the pool's own thread, read from the recording's.
        private int _arrivals;
        private int _empty;
        private readonly CancellationTokenRegistration _stopping;

        /// <summary>Written from the UI thread, read on the compositor's.</summary>
        private volatile bool _paused;

        /// <summary>
        /// The thread the session was built on — the one thread every Windows lets it be
        /// started from. Null when it was built off any dispatcher. See Start.
        /// </summary>
        private readonly DispatcherQueue? _home = DispatcherQueue.GetForCurrentThread();

        /// <summary>
        /// A stream nothing is written to: the clock, the pause and the end of a recording
        /// whose every frame is copied off the screen, because a session would draw a border
        /// round the whole display. See <see cref="RecordDisplayAsync"/>.
        /// </summary>
        public FrameStream(TimeSpan interval, CancellationToken cancellation)
        {
            _cadence = new FrameCadence(interval);
            _frames = Channel.CreateBounded<TimedFrame>(new BoundedChannelOptions(QueueDepth)
            {
                // Frames are turned away by hand rather than dropped by the channel,
                // so the one discarded can also be disposed. A capture frame holds a
                // texture; leaking one leaks video memory for the whole recording.
                FullMode = BoundedChannelFullMode.Wait,
                SingleReader = true,
                SingleWriter = true,
            });

            _stopping = cancellation.Register(() => _frames.Writer.TryComplete());
        }

        /// <param name="borderless">
        /// Whether Windows has said the session may go without its yellow border. See
        /// <see cref="GraphicsCaptureService.MayHideBorderAsync"/>.
        /// </param>
        public FrameStream(
            IDirect3DDevice device,
            GraphicsCaptureItem item,
            TimeSpan interval,
            bool borderless,
            CancellationToken cancellation)
            : this(interval, cancellation)
        {
            _pool = Direct3D11CaptureFramePool.CreateFreeThreaded(
                device,
                DirectXPixelFormat.B8G8R8A8UIntNormalized,
                BufferCount,
                item.Size);
            _pool.FrameArrived += OnFrameArrived;

            _session = _pool.CreateCaptureSession(item);

            DiagnosticLog.Debug(
                $"capture session opened on {item.Size.Width}x{item.Size.Height},"
                    + $" {BufferCount} buffers, a frame every {interval.TotalMilliseconds:0}ms");

            // Unlike a screenshot, which is almost never wanted with a pointer in it:
            // a recording of someone demonstrating something without the pointer is
            // missing the thing being demonstrated.
            _session.IsCursorCaptureEnabled = true;

            if (borderless)
            {
                GraphicsCaptureService.HideBorder(_session);
            }

            // A window that closes, or a display that is unplugged, ends the recording
            // with what it has rather than hanging on an item that will never deliver
            // another frame.
            item.Closed += (_, _) =>
            {
                DiagnosticLog.Debug("the capture item closed; the recording ends with what it has");
                _frames.Writer.TryComplete();
            };
        }

        /// <summary>Whether the compositor is behind this, or nothing is.</summary>
        public bool HasSession => _session is not null;

        /// <summary>How long the recording has been running.</summary>
        public TimeSpan Elapsed => _clock.Elapsed;

        /// <summary>Whether the recording is being held. Read by the audio track.</summary>
        public bool IsPaused => _paused;

        /// <summary>How many times the compositor said a frame was ready.</summary>
        public int Arrivals => _arrivals;

        /// <summary>How many of those had nothing to collect. See OnFrameArrived.</summary>
        public int Empty => _empty;

        /// <summary>Frames the rate did not call for.</summary>
        public int Dropped => _cadence.Dropped;

        /// <summary>Why the capture session would not start, if it would not.</summary>
        public string? NotStarted { get; private set; }

        /// <remarks>
        /// <para>
        /// The MP4 path calls this from <c>MediaStreamSource.Starting</c>, which is a
        /// media pipeline thread and not the one that built the session — and a
        /// <c>GraphicsCaptureSession</c> is not agile on every Windows. On Windows 11 the
        /// call works from anywhere; on the Windows 10 VDI that reported
        /// <c>0 frames from 0 arrivals</c> for weeks it answered
        /// <c>RPC_E_WRONG_THREAD</c>, every time, and every one of those recordings was
        /// taken by hand. So the start is sent back to the thread the session was built
        /// on, which is the UI thread and idle here: it is awaiting the transcode.
        /// </para>
        /// <para>
        /// The failure is still caught rather than thrown: an exception out of a WinRT
        /// event handler is returned to the native caller as an HRESULT and lost, and the
        /// recording carries on being taken by hand with nothing saying why. That is how
        /// the fault above read as a compositor that never signalled for as long as it
        /// did. The HRESULT is written out as a number because the message arrives in the
        /// machine's own language, and the number is the half that can be looked up.
        /// </para>
        /// </remarks>
        public void Start()
        {
            // Falls through when the queue will not take it, which only happens as the app
            // quits; the attempt below then fails and says so rather than doing nothing.
            if (_home is { HasThreadAccess: false } home && home.TryEnqueue(StartHere))
            {
                return;
            }

            StartHere();
        }

        private void StartHere()
        {
            _clock.Restart();

            if (_session is null)
            {
                DiagnosticLog.Debug("started with no capture session: every frame is copied off the screen");
                return;
            }

            try
            {
                _session.StartCapture();
            }
            catch (Exception exception)
            {
                NotStarted = $"{exception.GetType().Name} 0x{exception.HResult:X8}: {exception.Message}";
                DiagnosticLog.Write($"The capture session would not start: {NotStarted}");
                return;
            }

            // After the call, not before it. This line is read when a recording got no
            // frames at all, which is exactly when "did our own code even run" is the
            // question — and printed ahead of the call it reports, it answered that
            // question wrongly and looked like the platform refusing.
            DiagnosticLog.Debug("capture started");
        }

        /// <summary>
        /// Holds or resumes the recording.
        /// </summary>
        /// <remarks>
        /// The clock stops with it, which is what makes a pause a pause rather than a
        /// still: timestamps carry on from where they left off, so the held stretch is
        /// simply not in the file. Frames that arrive meanwhile are disposed rather than
        /// queued — each one holds a texture, and a recording paused for a minute would
        /// otherwise resume by playing that minute back.
        /// </remarks>
        public void SetPaused(bool paused)
        {
            if (paused == _paused)
            {
                return;
            }

            _paused = paused;
            if (paused)
            {
                _clock.Stop();
            }
            else
            {
                _clock.Start();
            }
        }

        /// <summary>
        /// Whether the recording has stopped and everything it captured has been taken.
        /// </summary>
        public bool IsFinished => _frames.Reader.Completion.IsCompleted;

        /// <summary>
        /// The next frame, or null when none arrived within <paramref name="wait"/>
        /// <em>and</em> null once the recording is over — <see cref="IsFinished"/> tells
        /// the two apart. The caller owns the frame it is given.
        /// </summary>
        /// <remarks>
        /// Neither path can wait for a frame indefinitely. The MP4 one owes the encoder a
        /// sample whether or not the screen moved (see <see cref="Mp4Frames"/>); the GIF one
        /// owes nothing — a GIF says how long each frame was on screen, so a motionless
        /// stretch is one frame with a long delay rather than a run of identical ones — but
        /// it still has to come up for air often enough to notice that the compositor has
        /// delivered nothing at all and start taking frames itself (see
        /// <see cref="Retakes"/>).
        /// </remarks>
        public async Task<TimedFrame?> NextAsync(TimeSpan wait)
        {
            // Tried before anything is allocated, because a recording of something that
            // is moving — which is most of them — has a frame ready every time.
            if (_frames.Reader.TryRead(out var ready))
            {
                return ready;
            }

            using var timeout = new CancellationTokenSource(wait);
            try
            {
                return await _frames.Reader.ReadAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                return null;
            }
            catch (ChannelClosedException)
            {
                return null;
            }
        }

        public void Dispose()
        {
            _frames.Writer.TryComplete();
            _clock.Stop();
            _stopping.Dispose();

            if (_pool is not null)
            {
                _pool.FrameArrived -= OnFrameArrived;
            }

            _session?.Dispose();
            _pool?.Dispose();

            // Whatever the encoder never asked for. Each queued frame holds a texture,
            // and a recording that ended early would otherwise leave a few behind.
            while (_frames.Reader.TryRead(out var frame))
            {
                frame.Frame.Dispose();
            }
        }

        private void OnFrameArrived(Direct3D11CaptureFramePool sender, object args)
        {
            // Counted before anything can go wrong with it. A recording that ends with no
            // frames and none dropped used to be two different faults wearing the same
            // face — a compositor that never signalled, and one that signalled with nothing
            // to collect — and there was no way to tell them apart from the log.
            var arrival = Interlocked.Increment(ref _arrivals);

            if (sender.TryGetNextFrame() is not { } frame)
            {
                Interlocked.Increment(ref _empty);
                return;
            }

            var elapsed = _clock.Elapsed;

            if (arrival == 1)
            {
                DiagnosticLog.Debug($"the compositor's first frame arrived at {elapsed:mm\\:ss\\.fff}");
            }

            if (_paused || !_cadence.ShouldKeep(elapsed) || !_frames.Writer.TryWrite(new TimedFrame(frame, elapsed)))
            {
                frame.Dispose();
            }
        }
    }
}
