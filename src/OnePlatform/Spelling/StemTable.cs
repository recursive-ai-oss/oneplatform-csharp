using System.Buffers;
using System.Buffers.Binary;
using System.Text;
using System.Text.Unicode;

namespace OnePlatform.Spelling;

/// <summary>
/// The stems of one dictionary in a few flat arrays: every stem as UTF-8 in a single byte block, an offset per stem, the index of its
/// flag set, and an open-addressing hash table of stem numbers. A dictionary of fifty thousand stems takes about one megabyte this way, where
/// a string and an entry object per stem took more than ten. Stems keep the order they were first added in, since suggestions depend on it.
/// </summary>
/// <remarks>Not thread-safe while stems are being added; read-only (and so safe to share between threads) once <see cref="Seal"/> has run.</remarks>
internal sealed class StemTable
{
    /// <summary>The longest stem kept, in UTF-16 units; longer lines in a word file are skipped by the reader.</summary>
    public const int MaxStemLength = 256;

    private byte[] _bytes;
    private int _used;
    private int[] _starts;     // stem i occupies _bytes[_starts[i].._starts[i + 1]]
    private int[] _flagSets;   // stem i's index into the caller's table of flag sets
    private byte[] _lengths;   // stem i's length in UTF-16 units, 255 when 255 or more
    private int[] _table;      // hash slot -> stem number + 1, 0 = empty
    private int _count;

    public StemTable(int expectedStems)
    {
        var n = Math.Clamp(expectedStems, 16, 4_000_000);
        _bytes = new byte[n * 10];
        _starts = new int[n + 1];
        _flagSets = new int[n];
        _lengths = new byte[n];
        _table = new int[TableSize(n)];
    }

    /// <summary>The number of distinct stems.</summary>
    public int Count => _count;

    private static int TableSize(int n)
    {
        var size = 32;
        while (size < n * 2)
        {
            size <<= 1;
        }

        return size;
    }

    // Eight bytes at a time, multiplied and folded; stable between runs.
    private static uint Hash(ReadOnlySpan<byte> utf8)
    {
        var h = 0x9E3779B97F4A7C15ul ^ (ulong)utf8.Length;
        var rest = utf8;
        while (rest.Length >= 8)
        {
            h = (h ^ BinaryPrimitives.ReadUInt64LittleEndian(rest)) * 0xFF51AFD7ED558CCDul;
            h ^= h >> 32;
            rest = rest[8..];
        }

        ulong tail = 0;
        for (var i = 0; i < rest.Length; i++)
        {
            tail |= (ulong)rest[i] << (8 * i);
        }

        h = (h ^ tail) * 0xC4CEB9FE1A85EC53ul;
        h ^= h >> 29;
        return (uint)h;
    }

    private ReadOnlySpan<byte> Stem(int i) => _bytes.AsSpan(_starts[i], _starts[i + 1] - _starts[i]);

    private static bool Encode(ReadOnlySpan<char> word, Span<byte> buffer, out int length)
    {
        length = 0;
        // A lone surrogate has no UTF-8 form, so it can never equal a stem read from a decoded file.
        if (word.Length > MaxStemLength)
        {
            return false;
        }

        // Most words are ASCII, where the vectorised narrowing is the whole conversion.
        if (Ascii.FromUtf16(word, buffer, out length) == OperationStatus.Done)
        {
            return true;
        }

        return Utf8.FromUtf16(word, buffer, out _, out length) == OperationStatus.Done;
    }

    private int Find(ReadOnlySpan<byte> key, uint hash)
    {
        var mask = _table.Length - 1;
        for (var slot = (int)(hash & (uint)mask); ; slot = (slot + 1) & mask)
        {
            var at = _table[slot];
            if (at == 0)
            {
                return -1 - slot; // free slot, for an insert
            }

            if (Stem(at - 1).SequenceEqual(key))
            {
                return at - 1;
            }
        }
    }

    /// <summary>The flag-set index of a stem, or -1 when it is not in the table.</summary>
    public int Get(ReadOnlySpan<char> word)
    {
        if (_count == 0)
        {
            return -1;
        }

        Span<byte> buffer = word.Length <= 40 ? stackalloc byte[120] : new byte[MaxStemLength * 3];
        if (!Encode(word, buffer, out var n))
        {
            return -1;
        }

        var key = buffer[..n];
        var found = Find(key, Hash(key));
        return found < 0 ? -1 : _flagSets[found];
    }

    /// <summary>Adds a stem. When it is already there nothing changes and its flag-set index is returned; otherwise -1.</summary>
    public int Add(ReadOnlySpan<char> word, int flagSet)
    {
        Span<byte> buffer = word.Length <= 40 ? stackalloc byte[120] : new byte[MaxStemLength * 3];
        if (!Encode(word, buffer, out var n))
        {
            return -1;
        }

        var key = buffer[..n];
        var hash = Hash(key);
        var found = Find(key, hash);
        if (found >= 0)
        {
            return _flagSets[found];
        }

        if (_count + 1 > _flagSets.Length)
        {
            Grow();
            found = Find(key, hash);
        }

        if (_used + n > _bytes.Length)
        {
            Array.Resize(ref _bytes, Math.Max(_bytes.Length * 2, _used + n));
        }

        key.CopyTo(_bytes.AsSpan(_used));
        _starts[_count] = _used;
        _used += n;
        _starts[_count + 1] = _used;
        _flagSets[_count] = flagSet;
        _lengths[_count] = (byte)Math.Min(word.Length, 255);
        _table[-1 - found] = ++_count;
        return -1;
    }

    /// <summary>Gives a stem already in the table another flag-set index.</summary>
    public void Replace(ReadOnlySpan<char> word, int flagSet)
    {
        Span<byte> buffer = word.Length <= 40 ? stackalloc byte[120] : new byte[MaxStemLength * 3];
        if (Encode(word, buffer, out var n))
        {
            var key = buffer[..n];
            var found = Find(key, Hash(key));
            if (found >= 0)
            {
                _flagSets[found] = flagSet;
            }
        }
    }

    private void Grow()
    {
        var n = _flagSets.Length * 2;
        Array.Resize(ref _flagSets, n);
        Array.Resize(ref _lengths, n);
        Array.Resize(ref _starts, n + 1);
        Rehash(TableSize(n));
    }

    private void Rehash(int size)
    {
        _table = new int[size];
        var mask = size - 1;
        for (var i = 0; i < _count; i++)
        {
            var slot = (int)(Hash(Stem(i)) & (uint)mask);
            while (_table[slot] != 0)
            {
                slot = (slot + 1) & mask;
            }

            _table[slot] = i + 1;
        }
    }

    /// <summary>Trims every array to what it holds; call once after the last <see cref="Add"/>.</summary>
    public void Seal()
    {
        Array.Resize(ref _bytes, _used);
        Array.Resize(ref _starts, _count + 1);
        Array.Resize(ref _flagSets, _count);
        Array.Resize(ref _lengths, _count);
        Rehash(TableSize(_count));
    }

    /// <summary>The flag-set index of stem <paramref name="i"/> (in insertion order).</summary>
    public int FlagSetAt(int i) => _flagSets[i];

    /// <summary>The length of stem <paramref name="i"/> in UTF-16 units, or 255 when it has 255 or more.</summary>
    public int LengthAt(int i) => _lengths[i];

    /// <summary>Decodes stem <paramref name="i"/> into <paramref name="buffer"/> (at least <see cref="MaxStemLength"/> long).</summary>
    public int CopyTo(int i, Span<char> buffer)
    {
        var stem = Stem(i);
        return Ascii.ToUtf16(stem, buffer, out var n) == OperationStatus.Done ? n : Encoding.UTF8.GetChars(stem, buffer);
    }
}
