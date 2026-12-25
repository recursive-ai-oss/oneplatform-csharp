using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Text;

namespace OnePlatform.DBus;

/// <summary>A D-Bus protocol violation in received or constructed data (bad signature, truncated message, limit exceeded).</summary>
public class DBusProtocolException : Exception
{
    /// <summary>Creates the exception with a message naming the violated rule.</summary>
    public DBusProtocolException(string message) : base(message)
    {
    }
}

/// <summary>
/// One D-Bus value together with its type, as a tree. Basic values are boxed, arrays and structs hold their items, a variant holds the
/// value inside it. There is no reflection involved: callers build values with the static factories and read them with the typed
/// accessors. Instances are immutable and safe to share between threads.
/// </summary>
public sealed class DBusValue
{
    private readonly object? _value;

    private DBusValue(string signature, object? value)
    {
        Signature = signature;
        _value = value;
    }

    /// <summary>The single complete type of this value, in D-Bus signature syntax (for example <c>s</c>, <c>a{sv}</c>, <c>(ii)</c>).</summary>
    public string Signature { get; }

    /// <summary>Creates a <c>y</c> value.</summary>
    public static DBusValue FromByte(byte value) => new("y", value);

    /// <summary>Creates a <c>b</c> value.</summary>
    public static DBusValue FromBoolean(bool value) => new("b", value);

    /// <summary>Creates an <c>n</c> value.</summary>
    public static DBusValue FromInt16(short value) => new("n", value);

    /// <summary>Creates a <c>q</c> value.</summary>
    public static DBusValue FromUInt16(ushort value) => new("q", value);

    /// <summary>Creates an <c>i</c> value.</summary>
    public static DBusValue FromInt32(int value) => new("i", value);

    /// <summary>Creates a <c>u</c> value.</summary>
    public static DBusValue FromUInt32(uint value) => new("u", value);

    /// <summary>Creates an <c>x</c> value.</summary>
    public static DBusValue FromInt64(long value) => new("x", value);

    /// <summary>Creates a <c>t</c> value.</summary>
    public static DBusValue FromUInt64(ulong value) => new("t", value);

    /// <summary>Creates a <c>d</c> value.</summary>
    public static DBusValue FromDouble(double value) => new("d", value);

    /// <summary>Creates an <c>h</c> value: an index into the message's file descriptor list. Descriptor passing itself is not implemented.</summary>
    public static DBusValue FromUnixFd(uint index) => new("h", index);

    /// <summary>Creates an <c>s</c> value.</summary>
    /// <exception cref="DBusProtocolException">The text contains a NUL character or an unpaired surrogate.</exception>
    public static DBusValue FromString(string value)
    {
        DBusText.CheckString(value);
        return new("s", value);
    }

    /// <summary>Creates an <c>o</c> value.</summary>
    /// <exception cref="DBusProtocolException">The text is not a valid object path.</exception>
    public static DBusValue FromObjectPath(string value)
    {
        if (!DBusText.IsValidPath(value))
        {
            throw new DBusProtocolException("Invalid object path '" + value + "'.");
        }

        return new("o", value);
    }

    /// <summary>Creates a <c>g</c> value (a type signature carried as data).</summary>
    /// <exception cref="DBusProtocolException">The text is not a valid signature.</exception>
    public static DBusValue FromTypeSignature(string value)
    {
        DBusSignature.Validate(value);
        return new("g", value);
    }

    /// <summary>Wraps a value in a <c>v</c> variant.</summary>
    public static DBusValue FromVariant(DBusValue inner) => new("v", inner ?? throw new ArgumentNullException(nameof(inner)));

    /// <summary>Creates an array. The element signature is required so empty arrays still have a type.</summary>
    /// <exception cref="DBusProtocolException">An item does not have the element type, or the signature is invalid.</exception>
    public static DBusValue FromArray(string elementSignature, IEnumerable<DBusValue> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        var sig = "a" + elementSignature;
        DBusSignature.ValidateSingle(sig);
        var list = items.ToArray();
        if (elementSignature == "y")
        {
            return new(sig, list.Select(i => i.GetByte()).ToArray());
        }

        foreach (var item in list)
        {
            if (item.Signature != elementSignature)
            {
                throw new DBusProtocolException("Array of '" + elementSignature + "' cannot hold a '" + item.Signature + "'.");
            }
        }

        return new(sig, list);
    }

    /// <summary>Creates a byte array (<c>ay</c>); the bytes are copied.</summary>
    public static DBusValue FromBytes(ReadOnlySpan<byte> bytes) => new("ay", bytes.ToArray());

    /// <summary>Creates an <c>as</c> array.</summary>
    public static DBusValue FromStrings(IEnumerable<string> items) => FromArray("s", items.Select(FromString));

    /// <summary>Creates a struct from its fields.</summary>
    /// <exception cref="DBusProtocolException">There are no fields.</exception>
    public static DBusValue FromStruct(params DBusValue[] fields)
    {
        if (fields.Length == 0)
        {
            throw new DBusProtocolException("A struct needs at least one field.");
        }

        var sb = new StringBuilder("(");
        foreach (var f in fields)
        {
            sb.Append(f.Signature);
        }

        sb.Append(')');
        DBusSignature.ValidateSingle(sb.ToString());
        return new(sb.ToString(), (DBusValue[])fields.Clone());
    }

    /// <summary>Creates a dictionary entry; only valid as an array element (see <see cref="FromDictionary"/>).</summary>
    public static DBusValue FromDictEntry(DBusValue key, DBusValue value)
    {
        var sig = "{" + key.Signature + value.Signature + "}";
        DBusSignature.ValidateSingle("a" + sig);
        return new(sig, new[] { key, value });
    }

    /// <summary>Creates a dictionary (<c>a{kv}</c>) of the given key and value types.</summary>
    public static DBusValue FromDictionary(string keySignature, string valueSignature, IEnumerable<KeyValuePair<DBusValue, DBusValue>> entries) =>
        FromArray("{" + keySignature + valueSignature + "}", entries.Select(e => FromDictEntry(e.Key, e.Value)));

    /// <summary>
    /// Creates an <c>a{sv}</c> dictionary. Each entry's variant holds the given value: a value that is already a variant
    /// (<see cref="FromVariant"/>) is used as it is, not wrapped again. For an entry whose variant holds another variant, pass
    /// <c>FromVariant(FromVariant(x))</c>.
    /// </summary>
    public static DBusValue FromOptions(IEnumerable<KeyValuePair<string, DBusValue>> entries) =>
        FromDictionary("s", "v", entries.Select(e => KeyValuePair.Create(FromString(e.Key), e.Value?.Signature == "v" ? e.Value : FromVariant(e.Value!))));

    // Property values for GetAll and PropertiesChanged: a property of type v is a variant inside the entry's variant, as Get sends it.
    internal static DBusValue FromProperties(IEnumerable<KeyValuePair<string, DBusValue>> properties) =>
        FromDictionary("s", "v", properties.Select(e => KeyValuePair.Create(FromString(e.Key), FromVariant(e.Value))));

    /// <summary>An empty <c>a{sv}</c>.</summary>
    public static DBusValue FromEmptyOptions() => FromOptions(System.Array.Empty<KeyValuePair<string, DBusValue>>());

    /// <summary>The boxed basic value, the item array or the variant's content.</summary>
    internal object? Raw => _value;

    /// <summary>True for any basic (non-container) type.</summary>
    public bool IsBasic => DBusSignature.IsBasic(Signature[0]);

    /// <summary>The value of a <c>y</c>.</summary>
    public byte GetByte() => Get<byte>('y');

    /// <summary>The value of a <c>b</c>.</summary>
    public bool GetBoolean() => Get<bool>('b');

    /// <summary>The value of an <c>n</c>.</summary>
    public short GetInt16() => Get<short>('n');

    /// <summary>The value of a <c>q</c>.</summary>
    public ushort GetUInt16() => Get<ushort>('q');

    /// <summary>The value of an <c>i</c>.</summary>
    public int GetInt32() => Get<int>('i');

    /// <summary>The value of a <c>u</c> (or the index of an <c>h</c>).</summary>
    public uint GetUInt32() => Signature[0] == 'h' ? Get<uint>('h') : Get<uint>('u');

    /// <summary>The value of an <c>x</c>.</summary>
    public long GetInt64() => Get<long>('x');

    /// <summary>The value of a <c>t</c>.</summary>
    public ulong GetUInt64() => Get<ulong>('t');

    /// <summary>The value of a <c>d</c>.</summary>
    public double GetDouble() => Get<double>('d');

    /// <summary>The text of an <c>s</c>, <c>o</c> or <c>g</c>.</summary>
    public string GetString()
    {
        if (Signature[0] is 's' or 'o' or 'g')
        {
            return (string)_value!;
        }

        throw WrongType("a string");
    }

    /// <summary>The content of a <c>v</c>.</summary>
    public DBusValue GetVariant() => Signature == "v" ? (DBusValue)_value! : throw WrongType("a variant");

    /// <summary>The items of an array (not <c>ay</c>) or the fields of a struct or dictionary entry.</summary>
    public IReadOnlyList<DBusValue> Items =>
        _value is DBusValue[] items ? items : throw WrongType("an array of values, a struct or a dictionary entry");

    /// <summary>The bytes of an <c>ay</c>.</summary>
    public ReadOnlySpan<byte> GetBytes() => _value is byte[] b ? b : throw WrongType("a byte array");

    /// <summary>Reads an <c>as</c> (or <c>ao</c>) as strings.</summary>
    public string[] GetStrings()
    {
        if (Signature is not ("as" or "ao" or "ag"))
        {
            throw WrongType("a string array");
        }

        return ((DBusValue[])_value!).Select(v => v.GetString()).ToArray();
    }

    /// <summary>Reads an <c>a{sv}</c> into a dictionary, unwrapping the variants. Later duplicate keys win.</summary>
    public Dictionary<string, DBusValue> GetOptions()
    {
        if (Signature != "a{sv}")
        {
            throw WrongType("a{sv}");
        }

        var result = new Dictionary<string, DBusValue>(StringComparer.Ordinal);
        foreach (var entry in (DBusValue[])_value!)
        {
            var kv = (DBusValue[])entry._value!;
            result[kv[0].GetString()] = kv[1].GetVariant();
        }

        return result;
    }

    /// <summary>A short human-readable form for logs and test failures.</summary>
    public override string ToString()
    {
        switch (Signature[0])
        {
            case 'v':
                return "<" + GetVariant() + ">";
            case 'a' when _value is byte[] b:
                return "bytes[" + b.Length + "]";
            case 'a' or '(' or '{':
                return (Signature[0] == 'a' ? "[" : "(") + string.Join(", ", Items.Select(i => i.ToString())) + (Signature[0] == 'a' ? "]" : ")");
            case 's' or 'o' or 'g':
                return "\"" + _value + "\"";
            default:
                return Convert.ToString(_value, System.Globalization.CultureInfo.InvariantCulture) ?? "";
        }
    }

    /// <summary>Compares two values by type and content.</summary>
    public static bool DeepEquals(DBusValue? a, DBusValue? b)
    {
        if (ReferenceEquals(a, b))
        {
            return true;
        }

        if (a is null || b is null || a.Signature != b.Signature)
        {
            return false;
        }

        switch (a._value)
        {
            case DBusValue[] x:
                var y = (DBusValue[])b._value!;
                return x.Length == y.Length && x.Zip(y).All(p => DeepEquals(p.First, p.Second));
            case DBusValue x:
                return DeepEquals(x, (DBusValue)b._value!);
            case byte[] x:
                return x.AsSpan().SequenceEqual((byte[])b._value!);
            default:
                return Equals(a._value, b._value);
        }
    }

    internal static DBusValue CreateArray(string signature, DBusValue[] items) => new(signature, items);

    internal static DBusValue CreateBytes(byte[] bytes) => new("ay", bytes);

    internal static DBusValue CreateContainer(string signature, DBusValue[] items) => new(signature, items);

    internal static DBusValue CreateBasic(string signature, object value) => new(signature, value);

    private T Get<T>(char type) =>
        Signature[0] == type && _value is T t ? t : throw WrongType(type.ToString());

    private InvalidOperationException WrongType(string wanted) =>
        new("The D-Bus value has type '" + Signature + "', not " + wanted + ".");
}

/// <summary>Validation of the strings the protocol restricts: names, paths and UTF-8 text.</summary>
internal static class DBusText
{
    public static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static void CheckString(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.Contains('\0'))
        {
            throw new DBusProtocolException("A D-Bus string cannot contain NUL.");
        }

        try
        {
            _ = StrictUtf8.GetByteCount(value);
        }
        catch (EncoderFallbackException)
        {
            throw new DBusProtocolException("A D-Bus string must be valid Unicode text.");
        }
    }

    /// <summary>Object path syntax: "/" or "/elem/elem" with elements of [A-Za-z0-9_]+ (specification, "Valid Object Paths").</summary>
    public static bool IsValidPath(string? p)
    {
        if (string.IsNullOrEmpty(p) || p[0] != '/' || p.Length > 4096)
        {
            return false;
        }

        if (p.Length == 1)
        {
            return true;
        }

        var prevSlash = true;
        for (var i = 1; i < p.Length; i++)
        {
            var c = p[i];
            if (c == '/')
            {
                if (prevSlash)
                {
                    return false;
                }

                prevSlash = true;
            }
            else if (char.IsAsciiLetterOrDigit(c) || c == '_')
            {
                prevSlash = false;
            }
            else
            {
                return false;
            }
        }

        return !prevSlash;
    }

    /// <summary>Member and error-element syntax: [A-Za-z_][A-Za-z0-9_]*, at most 255 characters.</summary>
    public static bool IsValidMember(string? s)
    {
        if (string.IsNullOrEmpty(s) || s.Length > 255 || char.IsAsciiDigit(s[0]))
        {
            return false;
        }

        foreach (var c in s)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c != '_')
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Interface and error-name syntax: two or more dot-separated elements of [A-Za-z_][A-Za-z0-9_]*.</summary>
    public static bool IsValidInterface(string? s)
    {
        if (string.IsNullOrEmpty(s) || s.Length > 255)
        {
            return false;
        }

        var parts = s.Split('.');
        return parts.Length >= 2 && parts.All(IsValidMember);
    }

    /// <summary>Bus name syntax: unique (":a.b") or well-known; elements may also contain '-', unique-name elements may start with a digit.</summary>
    public static bool IsValidBusName(string? s)
    {
        if (string.IsNullOrEmpty(s) || s.Length > 255)
        {
            return false;
        }

        var unique = s[0] == ':';
        var parts = (unique ? s[1..] : s).Split('.');
        if (parts.Length < 2)
        {
            return false;
        }

        foreach (var part in parts)
        {
            if (part.Length == 0 || (!unique && char.IsAsciiDigit(part[0])))
            {
                return false;
            }

            foreach (var c in part)
            {
                if (!char.IsAsciiLetterOrDigit(c) && c != '_' && c != '-')
                {
                    return false;
                }
            }
        }

        return true;
    }
}

/// <summary>Signature grammar checks (specification, "Type System").</summary>
internal static class DBusSignature
{
    public const int MaxLength = 255;
    public const int MaxDepth = 32;

    public static bool IsBasic(char c) => c is 'y' or 'b' or 'n' or 'q' or 'i' or 'u' or 'x' or 't' or 'd' or 's' or 'o' or 'g' or 'h';

    public static int AlignOf(char c) => c switch
    {
        'y' or 'g' or 'v' => 1,
        'n' or 'q' => 2,
        'b' or 'i' or 'u' or 'h' or 's' or 'o' or 'a' => 4,
        _ => 8,
    };

    /// <summary>Checks a signature made of zero or more complete types.</summary>
    public static void Validate(string sig)
    {
        if (sig.Length > MaxLength)
        {
            throw new DBusProtocolException("Signature longer than 255 bytes.");
        }

        var i = 0;
        while (i < sig.Length)
        {
            i = TypeEnd(sig, i, 0, 0);
        }
    }

    /// <summary>Checks that the signature is exactly one complete type.</summary>
    public static void ValidateSingle(string sig)
    {
        if (sig.Length == 0 || sig.Length > MaxLength || TypeEnd(sig, 0, 0, 0) != sig.Length)
        {
            throw new DBusProtocolException("'" + sig + "' is not a single complete type.");
        }
    }

    /// <summary>Returns the index just past the complete type starting at <paramref name="i"/>.</summary>
    public static int TypeEnd(string sig, int i, int arrays, int structs)
    {
        if (i >= sig.Length)
        {
            throw new DBusProtocolException("Signature ends inside a type.");
        }

        var c = sig[i];
        if (IsBasic(c) || c == 'v')
        {
            return i + 1;
        }

        switch (c)
        {
            case 'a':
                if (arrays >= MaxDepth)
                {
                    throw new DBusProtocolException("Arrays nested deeper than 32.");
                }

                if (i + 1 < sig.Length && sig[i + 1] == '{')
                {
                    // Dictionary entry: basic key, any value, exactly two types, and only directly inside an array.
                    if (i + 2 >= sig.Length || !IsBasic(sig[i + 2]))
                    {
                        throw new DBusProtocolException("Dictionary key must be a basic type.");
                    }

                    var vEnd = TypeEnd(sig, i + 3, arrays + 1, structs);
                    if (vEnd >= sig.Length || sig[vEnd] != '}')
                    {
                        throw new DBusProtocolException("Dictionary entry must have exactly a key and a value.");
                    }

                    return vEnd + 1;
                }

                return TypeEnd(sig, i + 1, arrays + 1, structs);
            case '(':
                if (structs >= MaxDepth)
                {
                    throw new DBusProtocolException("Structs nested deeper than 32.");
                }

                var p = i + 1;
                if (p < sig.Length && sig[p] == ')')
                {
                    throw new DBusProtocolException("Empty struct.");
                }

                while (p < sig.Length && sig[p] != ')')
                {
                    p = TypeEnd(sig, p, arrays, structs + 1);
                }

                if (p >= sig.Length)
                {
                    throw new DBusProtocolException("Struct is not closed.");
                }

                return p + 1;
            default:
                throw new DBusProtocolException("Unexpected '" + c + "' in signature.");
        }
    }
}
