using System.Buffers.Binary;
using OneAudio;
using RecursiveAI.OneMedia;
using RecursiveAI.OneMedia.Aiff;
using RecursiveAI.OneMedia.Caf;
using RecursiveAI.OneMedia.Codecs.Pcm;
using RecursiveAI.OneMedia.Riff;

namespace OnePlatform.Media;

/// <summary>
/// Reads uncompressed sound (WAV, AIFF, CAF: integers of 8 to 32 bits, 32 and 64-bit floats, A-law and mu-law) straight from
/// OneMedia's packets, since OneAudio has no decoder for it. A packet is a run of whole or partial frames in file order.
/// </summary>
internal sealed class PcmAudioDecoder : IAudioDecoder
{
    private readonly IDemuxer _demuxer;
    private readonly MediaTrack _track;
    private readonly PcmSampleFormat _format;
    private readonly int _channels;
    private readonly int _rate;
    private byte[] _carry = [];
    private int _carryAt, _carryLength;
    private bool _end;
    private long _position;

    private PcmAudioDecoder(IDemuxer demuxer, MediaTrack track, PcmSampleFormat format)
    {
        _demuxer = demuxer;
        _track = track;
        _format = format;
        _channels = track.Audio?.Channels ?? 0;
        _rate = track.Audio?.SampleRate ?? 0;
        if (_channels <= 0 || _rate <= 0 || format.BytesPerSample is < 1 or > 8)
        {
            throw new MediaUnsupportedException("pcm", "The uncompressed sound track does not state a sample rate and channel count.");
        }

        foreach (var t in demuxer.Tracks)
        {
            demuxer.SetTrackEnabled(t.Index, t.Index == track.Index);
        }

        var d = track.Duration;
        LengthFrames = d.IsKnown ? (long)Math.Round(d.ToTimeSpan().TotalSeconds * _rate) : -1;
    }

    /// <summary>A decoder when the file's first audio track is uncompressed sound in a container OneMedia describes the layout of, else null.</summary>
    public static PcmAudioDecoder? TryCreate(MediaFile file)
    {
        var track = file.Audio;
        if (track is null || file.Demuxer is not { } demuxer || track.Codec != RecursiveAI.OneMedia.CodecId.Pcm)
        {
            return null;
        }

        var pcm = demuxer switch
        {
            WavDemuxer w => w.Pcm,
            AiffDemuxer a => a.Pcm,
            CafDemuxer c => c.Pcm,
            _ => null,
        };
        return pcm is { } f ? new PcmAudioDecoder(demuxer, track, f) : null;
    }

    public AudioFormat Format => new(_rate, _channels, AudioFormat.DefaultMask(_channels), NativeSampleType.Lossy, 0);

    public long LengthFrames { get; }

    public long PositionFrames => _position;

    public bool CanSeek => _demuxer.CanSeek;

    public bool HasNativeIntegers => false;

    public int ReadInteger(Span<int> destination) => throw new NotSupportedException();

    public int Read(Span<float> destination)
    {
        var bps = _format.BytesPerSample;
        var frameBytes = _channels * bps;
        var want = destination.Length / _channels;
        if (want == 0)
        {
            return 0;
        }

        while (_carryLength - _carryAt < frameBytes && !_end)
        {
            if (!_demuxer.TryReadPacket(out var p))
            {
                _end = true;
                break;
            }

            if (p.Info.TrackIndex != _track.Index)
            {
                continue;
            }

            var left = _carryLength - _carryAt;
            if (_carryAt > 0)
            {
                _carry.AsSpan(_carryAt, left).CopyTo(_carry);
                _carryAt = 0;
                _carryLength = left;
            }

            if (_carry.Length < _carryLength + p.Data.Length)
            {
                Array.Resize(ref _carry, _carryLength + p.Data.Length);
            }

            p.Data.CopyTo(_carry.AsSpan(_carryLength));
            _carryLength += p.Data.Length;
        }

        var frames = Math.Min(want, (_carryLength - _carryAt) / frameBytes);
        var samples = frames * _channels;
        var src = _carry.AsSpan(_carryAt, samples * bps);
        for (var i = 0; i < samples; i++)
        {
            destination[i] = Sample(src.Slice(i * bps, bps));
        }

        _carryAt += frames * frameBytes;
        _position += frames;
        return frames;
    }

    public void Seek(long frame)
    {
        if (frame < 0 || (LengthFrames >= 0 && frame > LengthFrames))
        {
            throw new ArgumentOutOfRangeException(nameof(frame));
        }

        _demuxer.Seek(MediaTime.FromTimeSpan(TimeSpan.FromSeconds((double)frame / _rate)), SeekMode.PreviousKeyframe);
        _carryAt = _carryLength = 0;
        _end = false;
        // The demuxer resumes at a packet boundary at or before the target: read the first packet and drop the frames before it.
        _position = frame;
        if (!_demuxer.TryReadPacket(out var first))
        {
            _end = true;
            return;
        }

        var start = (long)Math.Round(_track.PresentationTime(first.Info).ToTimeSpan().TotalSeconds * _rate);
        var data = first.Data;
        if (_carry.Length < data.Length)
        {
            _carry = new byte[data.Length];
        }

        data.CopyTo(_carry);
        _carryLength = data.Length;
        var skip = Math.Clamp(frame - start, 0, _carryLength / (_channels * _format.BytesPerSample));
        _carryAt = (int)skip * _channels * _format.BytesPerSample;
    }

    public void Dispose()
    {
    }

    // One sample as a float in [-1, 1): signed integers by their top bits, unsigned 8-bit around 128, floats as they are, G.711 expanded.
    private float Sample(ReadOnlySpan<byte> b)
    {
        var big = _format.BigEndian;
        switch (_format.Encoding)
        {
            case PcmEncoding.FloatingPoint:
                return b.Length == 4
                    ? BitConverter.Int32BitsToSingle(big ? BinaryPrimitives.ReadInt32BigEndian(b) : BinaryPrimitives.ReadInt32LittleEndian(b))
                    : (float)BitConverter.Int64BitsToDouble(big ? BinaryPrimitives.ReadInt64BigEndian(b) : BinaryPrimitives.ReadInt64LittleEndian(b));
            case PcmEncoding.UnsignedInteger:
                return (b[0] - 128) / 128f;
            case PcmEncoding.MuLaw:
                return MuLaw(b[0]) / 32768f;
            case PcmEncoding.ALaw:
                return ALaw(b[0]) / 32768f;
            default:
            {
                var v = 0;
                for (var k = 0; k < b.Length; k++)
                {
                    v = (v << 8) | (big ? b[k] : b[b.Length - 1 - k]);
                }

                v <<= 32 - 8 * b.Length;
                return v / 2147483648f;
            }
        }
    }

    // ITU-T G.711 expansion.
    private static int MuLaw(byte u)
    {
        u = (byte)~u;
        var t = ((u & 0x0F) << 3) + 0x84;
        t <<= (u & 0x70) >> 4;
        return (u & 0x80) != 0 ? 0x84 - t : t - 0x84;
    }

    private static int ALaw(byte a)
    {
        a ^= 0x55;
        var t = (a & 0x0F) << 4;
        var seg = (a & 0x70) >> 4;
        t = seg switch { 0 => t + 8, 1 => t + 0x108, _ => (t + 0x108) << (seg - 1) };
        return (a & 0x80) != 0 ? t : -t;
    }
}
