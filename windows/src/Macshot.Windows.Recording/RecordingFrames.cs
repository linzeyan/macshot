using System.Runtime.InteropServices;

namespace Macshot.Windows.Recording;

/// <summary>
/// The pictures of a recording, read forwards: which one is on screen at a moment, as
/// top-down BGRA.
/// </summary>
/// <remarks>
/// <para>
/// An export asks for thousands of moments in order. <c>MediaComposition.GetThumbnailAsync</c>
/// answers each on its own — seek, decode from the key frame before, encode a JPEG — which on
/// the VM (4 cores) was 248ms for a 2038x1588 frame, and the JPEG's losses were in every
/// frame that came out. This is Media Foundation's source reader, which decodes each frame of
/// the file once and hands over the picture itself.
/// </para>
/// <para>
/// Through the vtable rather than a <c>[ComImport]</c> interface, for the reason
/// <c>GraphicsCaptureService</c> gives. The slots are the order of <c>mfreadwrite.h</c> and
/// <c>mfobjects.h</c>, counted from IUnknown's three.
/// </para>
/// <para>
/// One thread at a time, and not the UI's: reading a frame is the decoding of it.
/// </para>
/// </remarks>
internal sealed class RecordingFrames : IDisposable
{
    private const long TicksPerSecond = 10_000_000;

    /// <summary>
    /// How far short of a frame a moment may be and still be answered with it. A frame time
    /// is rounded in the file and the moment asked for was multiplied out, so the two miss
    /// each other by a hair. Half a frame at 120fps, the fastest macshot records.
    /// </summary>
    private const long Tolerance = TicksPerSecond / 240;

    /// <summary>Past this it is cheaper to start again from a key frame than to decode through.</summary>
    private const long SeekBeyond = 2 * TicksPerSecond;

    private const uint FirstVideoStream = 0xFFFFFFFC;
    private const uint AllStreams = 0xFFFFFFFE;
    private const uint EndOfStream = 0x2;
    private const uint CurrentTypeChanged = 0x20;

    private static readonly Guid MajorType = new("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
    private static readonly Guid Subtype = new("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
    private static readonly Guid FrameSize = new("1652c33d-d6b2-4012-b834-72030849a37d");
    private static readonly Guid DefaultStride = new("644b4e48-1e02-4516-b0eb-c01ca9d49ac6");
    private static readonly Guid Video = new("73646976-0000-0010-8000-00aa00389b71");
    private static readonly Guid Rgb32 = new("00000016-0000-0010-8000-00aa00389b71");
    private static readonly Guid TwoDimensionalBuffer = new("7dc9d5f9-9ed9-44ec-9bbf-0600bb589fbb");
    private static readonly Guid EnableVideoProcessing = new("0f81da2c-b537-4672-a8b2-a681b17307a3");

    private readonly bool _started;
    private readonly IntPtr _reader;
    private int _stride;
    private byte[]? _pixels;

    // The frame on screen and the one after it, whose time is what says how long the first
    // one stays there. A recording of a still screen has seconds between the two.
    private IntPtr _shown, _next;
    private long _shownAt, _nextAt;
    private readonly long _firstAt;
    private bool _copied;

    /// <param name="width">The size to hand frames over at, or 0 for the recording's own.</param>
    public RecordingFrames(string path, int width = 0, int height = 0)
    {
        try
        {
            Check(MFStartup(0x00020070, 0));
            _started = true;

            Check(MFCreateAttributes(out var options, 1));
            try
            {
                // What turns the decoder's YUV into BGRA, and scales.
                SetUInt32(options, EnableVideoProcessing, 1);
                Check(MFCreateSourceReaderFromURL(path, options, out _reader));
            }
            finally
            {
                Marshal.Release(options);
            }

            Check(Method<SetStreamSelection>(_reader, 4)(_reader, AllStreams, 0));
            Check(Method<SetStreamSelection>(_reader, 4)(_reader, FirstVideoStream, 1));

            Check(Method<GetNativeMediaType>(_reader, 5)(_reader, FirstVideoStream, 0, out var native));
            var (nativeWidth, nativeHeight) = SizeOf(native);
            Width = width > 0 ? width : nativeWidth;
            Height = height > 0 ? height : nativeHeight;

            Check(MFCreateMediaType(out var wanted));
            try
            {
                SetGuid(wanted, MajorType, Video);
                SetGuid(wanted, Subtype, Rgb32);
                SetUInt64(wanted, FrameSize, ((ulong)(uint)Width << 32) | (uint)Height);
                Check(Method<SetCurrentMediaType>(_reader, 7)(_reader, FirstVideoStream, IntPtr.Zero, wanted));
            }
            finally
            {
                Marshal.Release(wanted);
            }

            ReadLayout();
            Restart();
            _firstAt = _shownAt;
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public int Width { get; }

    public int Height { get; }

    /// <summary>
    /// The frame on screen at <paramref name="seconds"/>. The buffer is this object's: it is
    /// written over by the next call, and must not be drawn on.
    /// </summary>
    public byte[] At(double seconds)
    {
        var at = (long)Math.Round(seconds * TicksPerSecond) + Tolerance;

        if ((at < _shownAt && _shownAt > _firstAt) || at - _shownAt > SeekBeyond && at - _nextAt > SeekBeyond)
        {
            Seek(Math.Max(0, at));
        }

        while (_next != IntPtr.Zero && _nextAt <= at)
        {
            Release(ref _shown);
            (_shown, _shownAt) = (_next, _nextAt);
            _copied = false;
            _next = IntPtr.Zero;
            ReadNext();
        }

        if (!_copied)
        {
            Copy();
            _copied = true;
        }

        return _pixels!;
    }

    public void Dispose()
    {
        Release(ref _shown);
        Release(ref _next);
        if (_reader != IntPtr.Zero)
        {
            Marshal.Release(_reader);
        }

        if (_started)
        {
            _ = MFShutdown();
        }
    }

    private void Seek(long at)
    {
        Release(ref _shown);
        Release(ref _next);

        // VT_I8, which with no time format named is 100ns units.
        var position = new PropVariant { Type = 20, Value = at };
        Check(Method<SetCurrentPosition>(_reader, 8)(_reader, Guid.Empty, in position));
        Restart();
    }

    private void Restart()
    {
        ReadNext();
        if (_next == IntPtr.Zero)
        {
            throw new InvalidOperationException("The recording had no frame at the moment the export asked for.");
        }

        (_shown, _shownAt) = (_next, _nextAt);
        _copied = false;
        _next = IntPtr.Zero;
        ReadNext();
    }

    /// <summary>Decodes one frame into <see cref="_next"/>, or leaves it empty at the end.</summary>
    private void ReadNext()
    {
        var read = Method<ReadSample>(_reader, 9);
        while (true)
        {
            Check(read(_reader, FirstVideoStream, 0, out _, out var flags, out _nextAt, out _next));

            if ((flags & CurrentTypeChanged) != 0)
            {
                ReadLayout();
            }

            // Nothing and not the end is a gap in the stream, or the decoder settling.
            if (_next != IntPtr.Zero || (flags & EndOfStream) != 0)
            {
                return;
            }
        }
    }

    private void ReadLayout()
    {
        Check(Method<GetCurrentMediaType>(_reader, 6)(_reader, FirstVideoStream, out var current));
        try
        {
            if (Method<GetUInt32>(current, 7)(current, DefaultStride, out var stride) >= 0)
            {
                _stride = (int)stride;
            }
            else
            {
                // What Media Foundation takes an RGB type that does not say to mean.
                _stride = -Width * 4;
            }
        }
        finally
        {
            Marshal.Release(current);
        }
    }

    /// <remarks>
    /// The buffer is asked which way up it is. The media type's own stride said bottom up of
    /// frames that were top down (Windows 11 25H2, arm64), and believing it wrote every
    /// export upside down.
    /// </remarks>
    private void Copy()
    {
        _pixels ??= new byte[checked(Width * 4 * Height)];

        Check(Method<ConvertToContiguousBuffer>(_shown, 41)(_shown, out var buffer));
        try
        {
            if (Marshal.QueryInterface(buffer, in TwoDimensionalBuffer, out var picture) < 0)
            {
                Check(Method<LockBuffer>(buffer, 3)(buffer, out var data, IntPtr.Zero, IntPtr.Zero));
                CopyRows(_stride > 0 ? data : IntPtr.Add(data, -_stride * (Height - 1)), _stride);
                _ = Method<UnlockBuffer>(buffer, 4)(buffer);
                return;
            }

            try
            {
                Check(Method<LockPicture>(picture, 3)(picture, out var top, out var pitch));
                CopyRows(top, pitch);
                _ = Method<UnlockBuffer>(picture, 4)(picture);
            }
            finally
            {
                Marshal.Release(picture);
            }
        }
        finally
        {
            Marshal.Release(buffer);
        }
    }

    private void CopyRows(IntPtr top, int pitch)
    {
        var line = Width * 4;
        for (var row = 0; row < Height; row++)
        {
            Marshal.Copy(IntPtr.Add(top, row * pitch), _pixels!, row * line, line);
        }
    }

    private static (int Width, int Height) SizeOf(IntPtr type)
    {
        try
        {
            Check(Method<GetUInt64>(type, 8)(type, FrameSize, out var size));
            return ((int)(size >> 32), (int)(size & 0xFFFFFFFF));
        }
        finally
        {
            Marshal.Release(type);
        }
    }

    private static void SetUInt32(IntPtr attributes, Guid key, uint value) =>
        Check(Method<SetAttributeUInt32>(attributes, 21)(attributes, in key, value));

    private static void SetUInt64(IntPtr attributes, Guid key, ulong value) =>
        Check(Method<SetAttributeUInt64>(attributes, 22)(attributes, in key, value));

    private static void SetGuid(IntPtr attributes, Guid key, Guid value) =>
        Check(Method<SetAttributeGuid>(attributes, 24)(attributes, in key, in value));

    private static void Release(ref IntPtr pointer)
    {
        if (pointer != IntPtr.Zero)
        {
            Marshal.Release(pointer);
            pointer = IntPtr.Zero;
        }
    }

    private static void Check(int result) => Marshal.ThrowExceptionForHR(result);

    private static T Method<T>(IntPtr instance, int slot)
        where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(
            Marshal.ReadIntPtr(Marshal.ReadIntPtr(instance), slot * IntPtr.Size));

    [StructLayout(LayoutKind.Sequential)]
    private struct PropVariant
    {
        public ushort Type;
        public ushort Reserved1;
        public ushort Reserved2;
        public ushort Reserved3;
        public long Value;
        public IntPtr Rest;
    }

    [DllImport("mfplat.dll")]
    private static extern int MFStartup(uint version, uint flags);

    [DllImport("mfplat.dll")]
    private static extern int MFShutdown();

    [DllImport("mfplat.dll")]
    private static extern int MFCreateAttributes(out IntPtr attributes, uint size);

    [DllImport("mfplat.dll")]
    private static extern int MFCreateMediaType(out IntPtr type);

    [DllImport("mfreadwrite.dll", CharSet = CharSet.Unicode)]
    private static extern int MFCreateSourceReaderFromURL(string path, IntPtr attributes, out IntPtr reader);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetUInt32(IntPtr self, in Guid key, out uint value);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetUInt64(IntPtr self, in Guid key, out ulong value);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int SetAttributeUInt32(IntPtr self, in Guid key, uint value);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int SetAttributeUInt64(IntPtr self, in Guid key, ulong value);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int SetAttributeGuid(IntPtr self, in Guid key, in Guid value);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int SetStreamSelection(IntPtr self, uint stream, int selected);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetNativeMediaType(IntPtr self, uint stream, uint index, out IntPtr type);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetCurrentMediaType(IntPtr self, uint stream, out IntPtr type);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int SetCurrentMediaType(IntPtr self, uint stream, IntPtr reserved, IntPtr type);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int SetCurrentPosition(IntPtr self, in Guid timeFormat, in PropVariant position);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int ReadSample(
        IntPtr self, uint stream, uint control, out uint actual, out uint flags, out long time, out IntPtr sample);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int ConvertToContiguousBuffer(IntPtr self, out IntPtr buffer);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int LockBuffer(IntPtr self, out IntPtr data, IntPtr capacity, IntPtr length);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int LockPicture(IntPtr self, out IntPtr top, out int pitch);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int UnlockBuffer(IntPtr self);
}
