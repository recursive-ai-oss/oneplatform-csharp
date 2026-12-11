using System.Runtime.InteropServices;

namespace OnePlatform.Media.Linux;

/// <summary>
/// What the VA-API decoders share: the device and its decode context (surfaces for the decoded picture buffer), the read-back of a decoded
/// surface to a <see cref="VideoFrame"/>, and the output reordering queue. A codec subclass parses the stream, keeps the reference
/// bookkeeping and fills libva's parameter buffers.
/// </summary>
internal abstract unsafe class VaDecoderBase : IVideoDecoder
{
    protected readonly IVaDevice _device;
    protected readonly string _codec;
    protected readonly PriorityQueue<VideoFrame, long> _reorder = new();
    protected IVaSession? _session;
    protected int _surfW, _surfH, _slots, _sessionProfile, _sessionDepth;
    protected bool[] _slotBusy = [];
    protected int _reorderDepth;
    private byte* _planes;
    private long _planesSize;

    protected VaDecoderBase(string codec, IVaDevice device)
    {
        _codec = codec;
        _device = device;
    }

    /// <summary>Diagnostic line for <c>ONEPLATFORM_MEDIA_TRACE</c>.</summary>
    protected static void Trace(string line)
    {
        if (Environment.GetEnvironmentVariable("ONEPLATFORM_MEDIA_TRACE") is null)
        {
            return;
        }

        Console.Error.WriteLine(line);
        if (Environment.GetEnvironmentVariable("ONEPLATFORM_MEDIA_TRACE_FILE") is { Length: > 0 } f)
        {
            File.AppendAllText(f, line + "\n");
        }
    }

    /// <summary>Surfaces are allocated at sizes the hardware's macroblock or superblock grid divides.</summary>
    protected static int Align(int v) => (v + 15) & ~15;

    /// <summary>Opens (or reopens, when the picture size, depth or profile changed) the decode context with <paramref name="slots"/> surfaces. Reopening forgets every reference picture.</summary>
    protected bool EnsureSession(int profile, int bitDepth, int width, int height, int slots)
    {
        var w = Align(width);
        var h = Align(height);
        if (_session is not null && _sessionProfile == profile && _sessionDepth == bitDepth && _surfW == w && _surfH == h && _slots >= slots)
        {
            return false;
        }

        _session?.Dispose();
        _session = null;
        _session = _device.Open(profile, bitDepth, w, h, slots);
        _sessionProfile = profile;
        _sessionDepth = bitDepth;
        _surfW = w;
        _surfH = h;
        _slots = slots;
        _slotBusy = new bool[slots];
        var size = (long)w * h * 3 / 2 * (bitDepth > 8 ? 2 : 1);
        if (size > _planesSize)
        {
            if (_planes != null)
            {
                NativeMemory.Free(_planes);
            }

            _planes = (byte*)NativeMemory.Alloc((nuint)size);
            _planesSize = size;
        }

        return true;
    }

    protected int FreeSlot()
    {
        for (var i = 0; i < _slots; i++)
        {
            if (!_slotBusy[i])
            {
                return i;
            }
        }

        throw new MediaException("The decoded picture buffer is full.");
    }

    /// <summary>Reads a decoded surface and converts the visible rectangle to a frame.</summary>
    protected VideoFrame ReadFrame(int slot, int cropX, int cropY, int w, int h, TimeSpan pts, TimeSpan duration, YuvColor color)
    {
        _session!.Read(slot, _surfW, _surfH, _planes);
        var f = VideoFrame.Rent(w, h, pts, duration);
        YuvConvert.ToBgra(_planes, _sessionDepth, _surfW, _surfH, cropX, cropY, w, h, f.Writable, color);
        return f;
    }

    public void Decode(ReadOnlySpan<byte> sample, TimeSpan pts, TimeSpan duration, List<VideoFrame> output)
    {
        DecodeSample(sample, pts, duration);
        while (_reorder.Count > _reorderDepth)
        {
            output.Add(_reorder.Dequeue());
        }
    }

    protected abstract void DecodeSample(ReadOnlySpan<byte> sample, TimeSpan pts, TimeSpan duration);

    public void Flush(List<VideoFrame> output)
    {
        while (_reorder.Count > 0)
        {
            output.Add(_reorder.Dequeue());
        }
    }

    public virtual void Reset()
    {
        while (_reorder.Count > 0)
        {
            _reorder.Dequeue().Dispose();
        }

        Array.Clear(_slotBusy);
    }

    public void Dispose()
    {
        while (_reorder.Count > 0)
        {
            _reorder.Dequeue().Dispose();
        }

        _session?.Dispose();
        _session = null;
        if (_planes != null)
        {
            NativeMemory.Free(_planes);
            _planes = null;
        }
    }

    /// <summary>The raw bytes of a blittable struct.</summary>
    protected static ReadOnlySpan<byte> Bytes<T>(ref T value) where T : unmanaged => MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref value, 1));
}
