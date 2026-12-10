using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Buffers.Binary;
using System.Text;

namespace OnePlatform.DBus;

/// <summary>The four message types of the D-Bus protocol.</summary>
public enum DBusMessageType : byte
{
    /// <summary>A method call.</summary>
    MethodCall = 1,

    /// <summary>A successful reply to a method call.</summary>
    MethodReturn = 2,

    /// <summary>An error reply to a method call.</summary>
    Error = 3,

    /// <summary>A signal broadcast.</summary>
    Signal = 4,
}

/// <summary>Header flags of a message.</summary>
[Flags]
public enum DBusMessageOptions : byte
{
    /// <summary>No flags.</summary>
    None = 0,

    /// <summary>The caller does not want a reply.</summary>
    NoReplyExpected = 1,

    /// <summary>The bus must not start the destination service to deliver this call.</summary>
    NoAutoStart = 2,

    /// <summary>The call may block on interactive authorization.</summary>
    AllowInteractiveAuthorization = 4,
}

/// <summary>
/// A D-Bus message: header fields plus a body of typed values. <see cref="Parse"/> reads one from untrusted bytes with full bounds checks
/// and either returns a valid message or throws <see cref="DBusProtocolException"/>; it never reads outside the span and never loops
/// without consuming input.
/// </summary>
public sealed class DBusMessage
{
    /// <summary>Largest message accepted or sent, in bytes. The specification allows 128 MiB; this client caps lower to bound memory.</summary>
    public const int MaxMessageLength = 32 * 1024 * 1024;

    private const int MaxArrayLength = 64 * 1024 * 1024;
    private const int MaxValues = 1_000_000;

    /// <summary>Creates an empty message of the given type; use the static factories for the usual cases.</summary>
    public DBusMessage(DBusMessageType type)
    {
        Type = type;
    }

    /// <summary>The message type.</summary>
    public DBusMessageType Type { get; }

    /// <summary>Header flags.</summary>
    public DBusMessageOptions Flags { get; set; }

    /// <summary>The sender-assigned serial (nonzero once sent or parsed).</summary>
    public uint Serial { get; set; }

    /// <summary>For replies and errors, the serial of the call being answered.</summary>
    public uint ReplySerial { get; set; }

    /// <summary>Object path (calls and signals).</summary>
    public string? Path { get; set; }

    /// <summary>Interface name.</summary>
    public string? Interface { get; set; }

    /// <summary>Method or signal name.</summary>
    public string? Member { get; set; }

    /// <summary>Error name (errors).</summary>
    public string? ErrorName { get; set; }

    /// <summary>Destination bus name.</summary>
    public string? Destination { get; set; }

    /// <summary>Sender's unique name, filled in by the bus.</summary>
    public string? Sender { get; set; }

    /// <summary>
    /// File descriptors that travel with the message. A body value made with <see cref="DBusValue.FromUnixFd"/> is an index into this list.
    /// When sending, the caller keeps ownership of the handles (they are duplicated into the peer by the kernel). When a message is
    /// received, the handles belong to the message's reader, who disposes them. Only connections made with unix-fd support carry them.
    /// </summary>
    public IReadOnlyList<Microsoft.Win32.SafeHandles.SafeFileHandle> UnixFds { get; set; } = System.Array.Empty<Microsoft.Win32.SafeHandles.SafeFileHandle>();

    /// <summary>
    /// For a received method call: descriptors a handler wants to send back in its reply, which refer to <see cref="DBusValue.FromUnixFd"/>
    /// values in the reply body. The handler keeps ownership and disposes them once the call has been answered.
    /// </summary>
    public IReadOnlyList<Microsoft.Win32.SafeHandles.SafeFileHandle> ReplyUnixFds { get; set; } = System.Array.Empty<Microsoft.Win32.SafeHandles.SafeFileHandle>();

    /// <summary>How many descriptors the header says accompany the message (header field UNIX_FDS); set when parsed.</summary>
    public int UnixFdCount { get; private set; }

    /// <summary>The body values.</summary>
    public IReadOnlyList<DBusValue> Body { get; set; } = System.Array.Empty<DBusValue>();

    /// <summary>The body signature, derived from <see cref="Body"/>.</summary>
    public string BodySignature => string.Concat(Body.Select(b => b.Signature));

    /// <summary>Creates a method call.</summary>
    public static DBusMessage MethodCall(string? destination, string path, string? iface, string member, params DBusValue[] body) =>
        new(DBusMessageType.MethodCall) { Destination = destination, Path = path, Interface = iface, Member = member, Body = body };

    /// <summary>Creates a signal.</summary>
    public static DBusMessage Signal(string path, string iface, string member, params DBusValue[] body) =>
        new(DBusMessageType.Signal) { Path = path, Interface = iface, Member = member, Body = body };

    /// <summary>Creates the successful reply to <paramref name="call"/>.</summary>
    public static DBusMessage ReplyTo(DBusMessage call, params DBusValue[] body) =>
        new(DBusMessageType.MethodReturn) { ReplySerial = call.Serial, Destination = call.Sender, Body = body };

    /// <summary>Creates the error reply to <paramref name="call"/>.</summary>
    public static DBusMessage ErrorTo(DBusMessage call, string errorName, string text) =>
        new(DBusMessageType.Error) { ReplySerial = call.Serial, Destination = call.Sender, ErrorName = errorName, Body = new[] { DBusValue.FromString(text) } };

    /// <summary>Encodes this message in little-endian wire format using <see cref="Serial"/>.</summary>
    /// <exception cref="DBusProtocolException">A required header field is missing or invalid, or the message exceeds <see cref="MaxMessageLength"/>.</exception>
    public byte[] Serialize()
    {
        Validate();
        var bodyW = new Writer();
        foreach (var v in Body)
        {
            bodyW.Write(v);
        }

        var sig = BodySignature;
        DBusSignature.Validate(sig);
        var body = bodyW.ToArray();

        var w = new Writer();
        w.WriteByte((byte)'l');
        w.WriteByte((byte)Type);
        w.WriteByte((byte)Flags);
        w.WriteByte(1);
        w.WriteUInt32((uint)body.Length);
        w.WriteUInt32(Serial);
        var fields = w.BeginArray(8);
        Field(w, 1, "o", Path);
        Field(w, 2, "s", Interface);
        Field(w, 3, "s", Member);
        Field(w, 4, "s", ErrorName);
        if (ReplySerial != 0)
        {
            w.Align(8);
            w.WriteByte(5);
            w.WriteSignature("u");
            w.WriteUInt32(ReplySerial);
        }

        Field(w, 6, "s", Destination);
        Field(w, 7, "s", Sender);
        if (sig.Length > 0)
        {
            Field(w, 8, "g", sig);
        }

        if (UnixFds.Count > 0)
        {
            w.Align(8);
            w.WriteByte(9);
            w.WriteSignature("u");
            w.WriteUInt32((uint)UnixFds.Count);
        }

        w.EndArray(fields);
        w.Align(8);
        w.WriteBytes(body);
        var result = w.ToArray();
        if (result.Length > MaxMessageLength)
        {
            throw new DBusProtocolException("Message larger than " + MaxMessageLength + " bytes.");
        }

        return result;
    }

    /// <summary>Parses one complete message. The span must hold exactly one message, big- or little-endian.</summary>
    /// <exception cref="DBusProtocolException">The bytes are not a valid message.</exception>
    public static DBusMessage Parse(ReadOnlySpan<byte> data)
    {
        var total = FrameLength(data);
        if (total != data.Length)
        {
            throw new DBusProtocolException("Message length " + data.Length + " does not match its header (" + total + ").");
        }

        var r = new Reader(data);
        r.Pos = 1;
        var type = r.ReadByte();
        var flags = r.ReadByte();
        var version = r.ReadByte();
        if (version != 1)
        {
            throw new DBusProtocolException("Unsupported protocol version " + version + ".");
        }

        if (type is < 1 or > 4)
        {
            throw new DBusProtocolException("Unknown message type " + type + ".");
        }

        var bodyLen = r.ReadUInt32();
        var serial = r.ReadUInt32();
        if (serial == 0)
        {
            throw new DBusProtocolException("Message serial 0.");
        }

        var m = new DBusMessage((DBusMessageType)type) { Flags = (DBusMessageOptions)flags, Serial = serial };
        var fieldsLen = r.ReadUInt32();
        r.Align(8);
        var fieldsEnd = checked(r.Pos + (int)fieldsLen);
        if (fieldsEnd > data.Length)
        {
            throw new DBusProtocolException("Header fields run past the end of the message.");
        }

        string? bodySig = null;
        var seen = 0;
        while (r.Pos < fieldsEnd)
        {
            r.Align(8);
            if (r.Pos >= fieldsEnd)
            {
                break;
            }

            var code = r.ReadByte();
            var fsig = r.ReadSignatureString();
            string? s = null;
            uint u = 0;
            switch (fsig)
            {
                case "o":
                    s = r.ReadPath();
                    break;
                case "s":
                    s = r.ReadString();
                    break;
                case "g":
                    s = r.ReadSignatureString();
                    break;
                case "u":
                    u = r.ReadUInt32();
                    break;
                default:
                    // Unknown field types are skipped by reading a value of that type, per "Header Fields".
                    DBusSignature.ValidateSingle(fsig);
                    r.ReadValue(fsig, 0, 0);
                    continue;
            }

            if (r.Pos > fieldsEnd)
            {
                throw new DBusProtocolException("Header field runs past the header.");
            }

            var expected = code switch { 1 => "o", 2 or 3 or 4 or 6 or 7 => "s", 5 or 9 => "u", 8 => "g", _ => null };
            if (expected is null)
            {
                continue;
            }

            if (fsig != expected)
            {
                throw new DBusProtocolException("Header field " + code + " has type '" + fsig + "'.");
            }

            if ((seen & (1 << code)) != 0)
            {
                throw new DBusProtocolException("Duplicate header field " + code + ".");
            }

            seen |= 1 << code;
            switch (code)
            {
                case 1: m.Path = s; break;
                case 2: m.Interface = Check(s!, DBusText.IsValidInterface, "interface"); break;
                case 3: m.Member = Check(s!, DBusText.IsValidMember, "member"); break;
                case 4: m.ErrorName = Check(s!, DBusText.IsValidInterface, "error name"); break;
                case 5: m.ReplySerial = u; break;
                case 6: m.Destination = Check(s!, DBusText.IsValidBusName, "destination"); break;
                case 7: m.Sender = Check(s!, DBusText.IsValidBusName, "sender"); break;
                case 8: bodySig = s; break;
                case 9:
                    if (u > MaxUnixFds)
                    {
                        throw new DBusProtocolException("Message announces " + u + " file descriptors.");
                    }

                    m.UnixFdCount = (int)u;
                    break;
            }
        }

        if (r.Pos != fieldsEnd)
        {
            throw new DBusProtocolException("Header fields overrun their declared length.");
        }

        m.Validate();
        r.Align(8);
        if (r.Pos + (long)bodyLen != data.Length)
        {
            throw new DBusProtocolException("Body length does not match the message length.");
        }

        bodySig ??= "";
        DBusSignature.Validate(bodySig);
        var values = new List<DBusValue>();
        var si = 0;
        while (si < bodySig.Length)
        {
            var end = DBusSignature.TypeEnd(bodySig, si, 0, 0);
            values.Add(r.ReadValue(bodySig, si, 0));
            si = end;
        }

        if (r.Pos != data.Length)
        {
            throw new DBusProtocolException("Body has " + (data.Length - r.Pos) + " unread trailing bytes.");
        }

        m.Body = values;
        return m;
    }

    /// <summary>
    /// Given at least the first 16 bytes of a message, returns the total message length. Used to frame a byte stream.
    /// </summary>
    /// <exception cref="DBusProtocolException">The fixed header is invalid or the length exceeds <see cref="MaxMessageLength"/>.</exception>
    public static int FrameLength(ReadOnlySpan<byte> data)
    {
        if (data.Length < 16)
        {
            throw new DBusProtocolException("Message shorter than the 16-byte fixed header.");
        }

        var big = data[0] switch
        {
            (byte)'B' => true,
            (byte)'l' => false,
            _ => throw new DBusProtocolException("Unknown endianness byte " + data[0] + "."),
        };
        var bodyLen = big ? BinaryPrimitives.ReadUInt32BigEndian(data[4..]) : BinaryPrimitives.ReadUInt32LittleEndian(data[4..]);
        var fieldsLen = big ? BinaryPrimitives.ReadUInt32BigEndian(data[12..]) : BinaryPrimitives.ReadUInt32LittleEndian(data[12..]);
        if (fieldsLen > MaxArrayLength || bodyLen > MaxMessageLength)
        {
            throw new DBusProtocolException("Message section too large.");
        }

        var headerEnd = (16L + fieldsLen + 7) & ~7L;
        var total = headerEnd + bodyLen;
        if (total > MaxMessageLength)
        {
            throw new DBusProtocolException("Message larger than " + MaxMessageLength + " bytes.");
        }

        return (int)total;
    }

    /// <summary>Most descriptors one message may carry (the reference bus daemon's default limit).</summary>
    public const int MaxUnixFds = 16;

    /// <summary>Refuses a top-level descriptor value that points past <see cref="UnixFds"/>; the connection calls it before sending.</summary>
    internal void CheckFdIndexes()
    {
        foreach (var v in Body)
        {
            if (v.Signature == "h" && v.GetUInt32() >= (uint)UnixFds.Count)
            {
                throw new DBusProtocolException("A file descriptor value points at index " + v.GetUInt32() + " but the message carries " + UnixFds.Count + ".");
            }
        }
    }

    private void Validate()
    {
        void Need(object? v, string what)
        {
            if (v is null)
            {
                throw new DBusProtocolException(Type + " message without " + what + ".");
            }
        }

        switch (Type)
        {
            case DBusMessageType.MethodCall:
                Need(Path, "a path");
                Need(Member, "a member");
                break;
            case DBusMessageType.Signal:
                Need(Path, "a path");
                Need(Interface, "an interface");
                Need(Member, "a member");
                break;
            case DBusMessageType.MethodReturn:
                if (ReplySerial == 0)
                {
                    throw new DBusProtocolException("MethodReturn without a reply serial.");
                }

                break;
            case DBusMessageType.Error:
                Need(ErrorName, "an error name");
                if (ReplySerial == 0)
                {
                    throw new DBusProtocolException("Error without a reply serial.");
                }

                break;
        }

        if (Path is not null && !DBusText.IsValidPath(Path))
        {
            throw new DBusProtocolException("Invalid object path '" + Path + "'.");
        }

        if (Member is not null && !DBusText.IsValidMember(Member))
        {
            throw new DBusProtocolException("Invalid member name.");
        }

        if (Interface is not null && !DBusText.IsValidInterface(Interface))
        {
            throw new DBusProtocolException("Invalid interface name.");
        }
    }

    private static string Check(string s, Func<string?, bool> ok, string what) =>
        ok(s) ? s : throw new DBusProtocolException("Invalid " + what + " in header.");

    private static void Field(Writer w, byte code, string sig, string? value)
    {
        if (value is null)
        {
            return;
        }

        w.Align(8);
        w.WriteByte(code);
        w.WriteSignature(sig);
        switch (sig)
        {
            case "g":
                w.WriteSignature(value);
                break;
            default:
                w.WriteString(value);
                break;
        }
    }

    /// <summary>Appends marshalled values; positions are relative to the start of the message.</summary>
    private sealed class Writer
    {
        private byte[] _buf = new byte[256];
        private int _len;

        public byte[] ToArray() => _buf.AsSpan(0, _len).ToArray();

        private void Ensure(int n)
        {
            if ((long)_len + n > MaxMessageLength + 1024)
            {
                throw new DBusProtocolException("Message larger than " + MaxMessageLength + " bytes.");
            }

            if (_len + n > _buf.Length)
            {
                System.Array.Resize(ref _buf, Math.Max(_buf.Length * 2, _len + n));
            }
        }

        public void Align(int n)
        {
            var pad = (n - (_len & (n - 1))) & (n - 1);
            Ensure(pad);
            _buf.AsSpan(_len, pad).Clear();
            _len += pad;
        }

        public void WriteByte(byte b)
        {
            Ensure(1);
            _buf[_len++] = b;
        }

        public void WriteBytes(ReadOnlySpan<byte> b)
        {
            Ensure(b.Length);
            b.CopyTo(_buf.AsSpan(_len));
            _len += b.Length;
        }

        public void WriteUInt32(uint v)
        {
            Align(4);
            Ensure(4);
            BinaryPrimitives.WriteUInt32LittleEndian(_buf.AsSpan(_len), v);
            _len += 4;
        }

        public void WriteString(string s)
        {
            var bytes = DBusText.StrictUtf8.GetBytes(s);
            WriteUInt32((uint)bytes.Length);
            WriteBytes(bytes);
            WriteByte(0);
        }

        public void WriteSignature(string s)
        {
            if (s.Length > 255)
            {
                throw new DBusProtocolException("Signature longer than 255.");
            }

            WriteByte((byte)s.Length);
            WriteBytes(Encoding.ASCII.GetBytes(s));
            WriteByte(0);
        }

        /// <summary>Starts an array: writes the length slot, pads to the element alignment and returns where the data begins.</summary>
        public (int LenPos, int Start) BeginArray(int elementAlign)
        {
            WriteUInt32(0);
            var lenPos = _len - 4;
            Align(elementAlign);
            return (lenPos, _len);
        }

        public void EndArray((int LenPos, int Start) array)
        {
            var n = _len - array.Start;
            if (n > MaxArrayLength)
            {
                throw new DBusProtocolException("Array longer than 64 MiB.");
            }

            BinaryPrimitives.WriteUInt32LittleEndian(_buf.AsSpan(array.LenPos), (uint)n);
        }

        public void Write(DBusValue v)
        {
            var sig = v.Signature;
            switch (sig[0])
            {
                case 'y':
                    WriteByte((byte)v.Raw!);
                    break;
                case 'b':
                    WriteUInt32((bool)v.Raw! ? 1u : 0u);
                    break;
                case 'n':
                    Align(2);
                    Ensure(2);
                    BinaryPrimitives.WriteInt16LittleEndian(_buf.AsSpan(_len), (short)v.Raw!);
                    _len += 2;
                    break;
                case 'q':
                    Align(2);
                    Ensure(2);
                    BinaryPrimitives.WriteUInt16LittleEndian(_buf.AsSpan(_len), (ushort)v.Raw!);
                    _len += 2;
                    break;
                case 'i':
                    WriteUInt32(unchecked((uint)(int)v.Raw!));
                    break;
                case 'u' or 'h':
                    WriteUInt32((uint)v.Raw!);
                    break;
                case 'x':
                    Align(8);
                    Ensure(8);
                    BinaryPrimitives.WriteInt64LittleEndian(_buf.AsSpan(_len), (long)v.Raw!);
                    _len += 8;
                    break;
                case 't':
                    Align(8);
                    Ensure(8);
                    BinaryPrimitives.WriteUInt64LittleEndian(_buf.AsSpan(_len), (ulong)v.Raw!);
                    _len += 8;
                    break;
                case 'd':
                    Align(8);
                    Ensure(8);
                    BinaryPrimitives.WriteDoubleLittleEndian(_buf.AsSpan(_len), (double)v.Raw!);
                    _len += 8;
                    break;
                case 's' or 'o':
                    WriteString((string)v.Raw!);
                    break;
                case 'g':
                    WriteSignature((string)v.Raw!);
                    break;
                case 'v':
                    var inner = (DBusValue)v.Raw!;
                    WriteSignature(inner.Signature);
                    Write(inner);
                    break;
                case 'a':
                    var arr = BeginArray(DBusSignature.AlignOf(sig[1]));
                    if (v.Raw is byte[] bytes)
                    {
                        WriteBytes(bytes);
                    }
                    else
                    {
                        foreach (var item in (DBusValue[])v.Raw!)
                        {
                            Write(item);
                        }
                    }

                    EndArray(arr);
                    break;
                case '(' or '{':
                    Align(8);
                    foreach (var f in (DBusValue[])v.Raw!)
                    {
                        Write(f);
                    }

                    break;
                default:
                    throw new DBusProtocolException("Cannot write type '" + sig + "'.");
            }
        }
    }

    /// <summary>Bounds-checked reader over a whole message; handles both byte orders.</summary>
    private sealed class Reader
    {
        private readonly byte[] _data;
        private readonly bool _big;
        private int _values;

        public Reader(ReadOnlySpan<byte> data)
        {
            _data = data.ToArray();
            _big = data[0] == (byte)'B';
        }

        public int Pos { get; set; }

        private ReadOnlySpan<byte> Take(int n)
        {
            if (n < 0 || n > _data.Length - Pos)
            {
                throw new DBusProtocolException("Message is truncated.");
            }

            var s = _data.AsSpan(Pos, n);
            Pos += n;
            return s;
        }

        public void Align(int n)
        {
            var pad = (n - (Pos & (n - 1))) & (n - 1);
            // The specification requires alignment padding to be nul bytes.
            if (!Take(pad).IndexOfAnyExcept((byte)0).Equals(-1))
            {
                throw new DBusProtocolException("Alignment padding is not zero.");
            }
        }

        public byte ReadByte() => Take(1)[0];

        public uint ReadUInt32()
        {
            Align(4);
            var s = Take(4);
            return _big ? BinaryPrimitives.ReadUInt32BigEndian(s) : BinaryPrimitives.ReadUInt32LittleEndian(s);
        }

        public string ReadString()
        {
            var len = ReadUInt32();
            if (len > MaxArrayLength)
            {
                throw new DBusProtocolException("String too long.");
            }

            var s = Take((int)len);
            if (Take(1)[0] != 0)
            {
                throw new DBusProtocolException("String is not NUL-terminated.");
            }

            if (s.Contains((byte)0))
            {
                throw new DBusProtocolException("String contains NUL.");
            }

            try
            {
                return DBusText.StrictUtf8.GetString(s);
            }
            catch (ArgumentException)
            {
                throw new DBusProtocolException("String is not valid UTF-8.");
            }
        }

        public string ReadPath()
        {
            var s = ReadString();
            return DBusText.IsValidPath(s) ? s : throw new DBusProtocolException("Invalid object path in message.");
        }

        public string ReadSignatureString()
        {
            var len = ReadByte();
            var s = Take(len);
            if (Take(1)[0] != 0)
            {
                throw new DBusProtocolException("Signature is not NUL-terminated.");
            }

            foreach (var b in s)
            {
                if (b is 0 or > 127)
                {
                    throw new DBusProtocolException("Signature has a non-ASCII byte.");
                }
            }

            var str = Encoding.ASCII.GetString(s);
            DBusSignature.Validate(str);
            return str;
        }

        public DBusValue ReadValue(string sig, int at, int variantDepth)
        {
            if (++_values > MaxValues)
            {
                throw new DBusProtocolException("Message holds too many values.");
            }

            var c = sig[at];
            switch (c)
            {
                case 'y': return DBusValue.FromByte(ReadByte());
                case 'b':
                    var b = ReadUInt32();
                    return b > 1 ? throw new DBusProtocolException("Boolean is neither 0 nor 1.") : DBusValue.FromBoolean(b == 1);
                case 'n':
                    Align(2);
                    var n = Take(2);
                    return DBusValue.FromInt16(_big ? BinaryPrimitives.ReadInt16BigEndian(n) : BinaryPrimitives.ReadInt16LittleEndian(n));
                case 'q':
                    Align(2);
                    var q = Take(2);
                    return DBusValue.FromUInt16(_big ? BinaryPrimitives.ReadUInt16BigEndian(q) : BinaryPrimitives.ReadUInt16LittleEndian(q));
                case 'i': return DBusValue.FromInt32(unchecked((int)ReadUInt32()));
                case 'u': return DBusValue.FromUInt32(ReadUInt32());
                case 'h': return DBusValue.FromUnixFd(ReadUInt32());
                case 'x':
                    Align(8);
                    var x = Take(8);
                    return DBusValue.FromInt64(_big ? BinaryPrimitives.ReadInt64BigEndian(x) : BinaryPrimitives.ReadInt64LittleEndian(x));
                case 't':
                    Align(8);
                    var t = Take(8);
                    return DBusValue.FromUInt64(_big ? BinaryPrimitives.ReadUInt64BigEndian(t) : BinaryPrimitives.ReadUInt64LittleEndian(t));
                case 'd':
                    Align(8);
                    var d = Take(8);
                    return DBusValue.FromDouble(_big ? BinaryPrimitives.ReadDoubleBigEndian(d) : BinaryPrimitives.ReadDoubleLittleEndian(d));
                case 's': return DBusValue.FromString(ReadString());
                case 'o': return DBusValue.FromObjectPath(ReadPath());
                case 'g': return DBusValue.FromTypeSignature(ReadSignatureString());
                case 'v':
                    if (variantDepth >= 32)
                    {
                        throw new DBusProtocolException("Variants nested deeper than 32.");
                    }

                    var inner = ReadSignatureString();
                    DBusSignature.ValidateSingle(inner);
                    return DBusValue.FromVariant(ReadValue(inner, 0, variantDepth + 1));
                case 'a':
                    var elemEnd = DBusSignature.TypeEnd(sig, at, 0, 0);
                    var elemSig = sig.Substring(at + 1, elemEnd - at - 1);
                    var len = ReadUInt32();
                    if (len > MaxArrayLength)
                    {
                        throw new DBusProtocolException("Array longer than 64 MiB.");
                    }

                    Align(DBusSignature.AlignOf(elemSig[0]));
                    if (len > _data.Length - Pos)
                    {
                        throw new DBusProtocolException("Array runs past the end of the message.");
                    }

                    var end = Pos + (int)len;
                    if (elemSig == "y")
                    {
                        return DBusValue.CreateBytes(Take((int)len).ToArray());
                    }

                    var items = new List<DBusValue>();
                    while (Pos < end)
                    {
                        items.Add(ReadValue(elemSig, 0, variantDepth));
                    }

                    if (Pos != end)
                    {
                        throw new DBusProtocolException("Array element crosses the array's end.");
                    }

                    return DBusValue.CreateArray(sig.Substring(at, elemEnd - at), items.ToArray());
                case '(' or '{':
                    Align(8);
                    // A dictionary entry is only ever an array element: basic key, then one value type, then '}'.
                    var close = c == '{' ? DBusSignature.TypeEnd(sig, at + 2, 0, 0) + 1 : DBusSignature.TypeEnd(sig, at, 0, 0);
                    var fields = new List<DBusValue>();
                    var p = at + 1;
                    while (p < close - 1)
                    {
                        var fe = DBusSignature.TypeEnd(sig, p, 0, 0);
                        fields.Add(ReadValue(sig, p, variantDepth));
                        p = fe;
                    }

                    return DBusValue.CreateContainer(sig.Substring(at, close - at), fields.ToArray());
                default:
                    throw new DBusProtocolException("Cannot read type '" + c + "'.");
            }
        }
    }
}
