using System.Buffers.Binary;
using System.Text;
using OnePlatform.DBus;

namespace OnePlatform.Tests.DBus;

public class MarshalTests
{
    private static DBusValue[] Everything() => new[]
    {
        DBusValue.FromByte(0xAB),
        DBusValue.FromBoolean(true),
        DBusValue.FromInt16(-2),
        DBusValue.FromUInt16(65000),
        DBusValue.FromInt32(-5),
        DBusValue.FromUInt32(7),
        DBusValue.FromInt64(-1L << 40),
        DBusValue.FromUInt64(ulong.MaxValue),
        DBusValue.FromDouble(3.25),
        DBusValue.FromString("héllo ☃ 𝄞"),
        DBusValue.FromObjectPath("/org/example/a_1"),
        DBusValue.FromTypeSignature("a{sv}"),
        DBusValue.FromUnixFd(3),
        DBusValue.FromVariant(DBusValue.FromStruct(DBusValue.FromInt32(1), DBusValue.FromString("x"))),
        DBusValue.FromVariant(DBusValue.FromVariant(DBusValue.FromDouble(-0.5))),
        DBusValue.FromArray("i", new[] { DBusValue.FromInt32(1), DBusValue.FromInt32(2), DBusValue.FromInt32(3) }),
        DBusValue.FromArray("s", Array.Empty<DBusValue>()),
        DBusValue.FromArray("x", Array.Empty<DBusValue>()),
        DBusValue.FromBytes(new byte[] { 1, 2, 3, 4, 5 }),
        DBusValue.FromOptions(new KeyValuePair<string, DBusValue>[]
        {
            new("a", DBusValue.FromInt32(1)),
            new("b", DBusValue.FromStrings(new[] { "p", "q" })),
            new("c", DBusValue.FromOptions(new KeyValuePair<string, DBusValue>[] { new("deep", DBusValue.FromBoolean(false)) })),
        }),
        DBusValue.FromStruct(DBusValue.FromByte(1), DBusValue.FromInt64(2),
            DBusValue.FromArray("(yy)", new[] { DBusValue.FromStruct(DBusValue.FromByte(9), DBusValue.FromByte(8)) })),
        DBusValue.FromDictionary("u", "as", new[]
        {
            KeyValuePair.Create(DBusValue.FromUInt32(5), DBusValue.FromStrings(new[] { "five" })),
        }),
        DBusValue.FromArray("a(ia{sv})", Array.Empty<DBusValue>()),
    };

    [Fact]
    public void EveryTypeSurvivesARoundTrip()
    {
        var body = Everything();
        var call = DBusMessage.MethodCall("org.example.Svc", "/obj", "org.example.I", "M", body);
        call.Serial = 42;
        call.Flags = DBusMessageOptions.NoReplyExpected;
        var bytes = call.Serialize();
        var back = DBusMessage.Parse(bytes);

        Assert.Equal(DBusMessageType.MethodCall, back.Type);
        Assert.Equal(42u, back.Serial);
        Assert.Equal(DBusMessageOptions.NoReplyExpected, back.Flags);
        Assert.Equal("org.example.Svc", back.Destination);
        Assert.Equal("/obj", back.Path);
        Assert.Equal("org.example.I", back.Interface);
        Assert.Equal("M", back.Member);
        Assert.Equal(call.BodySignature, back.BodySignature);
        Assert.Equal(body.Length, back.Body.Count);
        for (var i = 0; i < body.Length; i++)
        {
            Assert.True(DBusValue.DeepEquals(body[i], back.Body[i]), "value " + i + " " + body[i].Signature + " differs: " + back.Body[i]);
        }

    }

    [Fact]
    public void ValuesAreAlignedRelativeToTheMessageStart()
    {
        // Body "yux": byte at body start, u padded to 4, x padded to 8.
        var m = DBusMessage.Signal("/p", "org.example.I", "S", DBusValue.FromByte(1), DBusValue.FromUInt32(0x11223344), DBusValue.FromInt64(2));
        m.Serial = 1;
        var bytes = m.Serialize();
        var bodyStart = bytes.Length - 16;
        Assert.Equal(0, bodyStart % 8);
        Assert.Equal(1, bytes[bodyStart]);
        Assert.Equal(0x11223344u, BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(bodyStart + 4)));
        Assert.Equal(2L, BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(bodyStart + 8)));
        Assert.Equal(bytes.Length, DBusMessage.FrameLength(bytes));
    }

    [Fact]
    public void EmptyArrayStillPadsToTheElementAlignment()
    {
        var m = DBusMessage.Signal("/p", "org.example.I", "S", DBusValue.FromArray("x", Array.Empty<DBusValue>()), DBusValue.FromByte(7));
        m.Serial = 1;
        var bytes = m.Serialize();
        // Body: 4 length bytes, 4 padding bytes to the 8-byte element alignment, then the byte.
        Assert.Equal(9u, BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(4)));
        Assert.Equal(7, bytes[^1]);
        Assert.True(DBusValue.DeepEquals(m.Body[0], DBusMessage.Parse(bytes).Body[0]));
    }

    [Fact]
    public void BigEndianMessagesAreRead()
    {
        // method call /a, member M, body signature "uqx" = 0x01020304, 0x0506, 0x0708090A0B0C0D0E; written big-endian by hand.
        var w = new BeWriter();
        w.Byte('B'); w.Byte(1); w.Byte(0); w.Byte(1);
        var bodyLenAt = w.Reserve32();
        w.U32(9);
        var fieldsLenAt = w.Reserve32();
        var fieldsStart = w.Length;
        w.Align(8); w.Byte(1); w.Sig("o"); w.Str("/a");
        w.Align(8); w.Byte(3); w.Sig("s"); w.Str("M");
        w.Align(8); w.Byte(8); w.Sig("g"); w.Sig("uqx");
        w.Patch32(fieldsLenAt, (uint)(w.Length - fieldsStart));
        w.Align(8);
        var bodyStart = w.Length;
        w.U32(0x01020304); w.U16(0x0506); w.Align(8); w.U64(0x0708090A0B0C0D0E);
        w.Patch32(bodyLenAt, (uint)(w.Length - bodyStart));

        var m = DBusMessage.Parse(w.ToArray());
        Assert.Equal(9u, m.Serial);
        Assert.Equal("/a", m.Path);
        Assert.Equal("M", m.Member);
        Assert.Equal(0x01020304u, m.Body[0].GetUInt32());
        Assert.Equal((ushort)0x0506, m.Body[1].GetUInt16());
        Assert.Equal(0x0708090A0B0C0D0EL, m.Body[2].GetInt64());
    }

    [Theory]
    [InlineData("")]
    [InlineData("a")]
    [InlineData("(")]
    [InlineData("()")]
    [InlineData("a{vs}")]
    [InlineData("a{sss}")]
    [InlineData("z")]
    [InlineData("(i")]
    public void BadSignaturesAreRejected(string signature) =>
        Assert.Throws<DBusProtocolException>(() => DBusValue.FromArray(signature, Array.Empty<DBusValue>()));

    [Fact]
    public void DeeplyNestedSignaturesAreRejected()
    {
        Assert.Throws<DBusProtocolException>(() => DBusValue.FromTypeSignature(new string('a', 33) + "i"));
        Assert.Throws<DBusProtocolException>(() => DBusValue.FromTypeSignature(new string('(', 33) + "i" + new string(')', 33)));
        DBusValue.FromTypeSignature(new string('a', 32) + "i");
    }

    [Fact]
    public void MalformedMessagesThrowTypedExceptions()
    {
        var good = Sample();
        // Every truncation must be rejected, not crash.
        for (var n = 0; n < good.Length; n++)
        {
            Assert.Throws<DBusProtocolException>(() => DBusMessage.Parse(good.AsSpan(0, n)));
        }

        // Flip every byte: it either parses or throws DBusProtocolException, never anything else.
        for (var i = 0; i < good.Length; i++)
        {
            var copy = (byte[])good.Clone();
            copy[i] ^= 0xFF;
            try
            {
                DBusMessage.Parse(copy);
            }
            catch (DBusProtocolException)
            {
            }
        }
    }

    [Fact]
    public void BadBooleanStringAndLengthsAreRejected()
    {
        var m = DBusMessage.Signal("/p", "org.example.I", "S", DBusValue.FromBoolean(true));
        m.Serial = 1;
        var bytes = m.Serialize();
        bytes[^4] = 2;
        Assert.Throws<DBusProtocolException>(() => DBusMessage.Parse(bytes));

        var s = DBusMessage.Signal("/p", "org.example.I", "S", DBusValue.FromString("ab"));
        s.Serial = 1;
        var sb = s.Serialize();
        sb[^2] = 0; // NUL inside the text
        Assert.Throws<DBusProtocolException>(() => DBusMessage.Parse(sb));
        var sc = s.Serialize();
        sc[^1] = 1; // not NUL-terminated
        Assert.Throws<DBusProtocolException>(() => DBusMessage.Parse(sc));

        var huge = Sample();
        BinaryPrimitives.WriteUInt32LittleEndian(huge.AsSpan(4), 0x7FFFFFFF);
        Assert.Throws<DBusProtocolException>(() => DBusMessage.FrameLength(huge));
        Assert.Throws<DBusProtocolException>(() => DBusValue.FromString("a\0b"));
        Assert.Throws<DBusProtocolException>(() => DBusValue.FromObjectPath("/a/"));
        Assert.Throws<DBusProtocolException>(() => DBusValue.FromArray("i", new[] { DBusValue.FromString("x") }));
    }

    [Fact]
    public void AlignmentPaddingThatIsNotNulIsRejected()
    {
        // A byte then a uint32: three padding bytes sit between them (D-Bus specification, Marshaling).
        var m = DBusMessage.Signal("/p", "org.example.I", "S", DBusValue.FromByte(1), DBusValue.FromUInt32(5));
        m.Serial = 1;
        var bytes = m.Serialize();
        Assert.Equal(5u, DBusMessage.Parse(bytes).Body[1].GetUInt32());
        bytes[^7] = 0x55;
        Assert.Throws<DBusProtocolException>(() => DBusMessage.Parse(bytes));
    }

    [Fact]
    public void InvalidUtf8InAStringIsRejected()
    {
        var m = DBusMessage.Signal("/p", "org.example.I", "S", DBusValue.FromString("ab"));
        m.Serial = 1;
        var bytes = m.Serialize();
        bytes[^3] = 0xFF; // invalid UTF-8 lead byte
        Assert.Throws<DBusProtocolException>(() => DBusMessage.Parse(bytes));
    }

    [Fact]
    public void ArrayLengthPastTheMessageIsRejected()
    {
        var m = DBusMessage.Signal("/p", "org.example.I", "S", DBusValue.FromArray("u", new[] { DBusValue.FromUInt32(1) }));
        m.Serial = 1;
        var bytes = m.Serialize();
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(bytes.Length - 8), 4000);
        Assert.Throws<DBusProtocolException>(() => DBusMessage.Parse(bytes));
    }

    [Fact]
    public void MissingRequiredFieldsAreRejected()
    {
        var m = new DBusMessage(DBusMessageType.MethodCall) { Serial = 1, Member = "M" };
        Assert.Throws<DBusProtocolException>(() => m.Serialize());
        var r = new DBusMessage(DBusMessageType.MethodReturn) { Serial = 1 };
        Assert.Throws<DBusProtocolException>(() => r.Serialize());
    }

    [Fact]
    public void FuzzFindingEmptyHeaderFieldSignatureIsRejected()
    {
        // Found by the message fuzzer: an unknown header field whose variant signature was empty made the reader index past the signature.
        var bytes = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "testdata", "dbus", "empty-field-signature.bin"));
        Assert.Throws<DBusProtocolException>(() => DBusMessage.Parse(bytes));
    }

    [Fact]
    public void FrameLengthMatchesWhatWasWritten()
    {
        var bytes = Sample();
        Assert.Equal(bytes.Length, DBusMessage.FrameLength(bytes.AsSpan(0, 16)));
    }

    private static byte[] Sample()
    {
        var m = DBusMessage.MethodCall("org.example.Svc", "/obj", "org.example.I", "M", Everything());
        m.Serial = 3;
        return m.Serialize();
    }

    private sealed class BeWriter
    {
        private readonly List<byte> _b = new();

        public int Length => _b.Count;

        public byte[] ToArray() => _b.ToArray();

        public void Byte(int v) => _b.Add((byte)v);

        public void Byte(char v) => _b.Add((byte)v);

        public void Align(int n)
        {
            while (_b.Count % n != 0)
            {
                _b.Add(0);
            }
        }

        public void U16(ushort v)
        {
            Align(2);
            _b.Add((byte)(v >> 8));
            _b.Add((byte)v);
        }

        public void U32(uint v)
        {
            Align(4);
            for (var s = 24; s >= 0; s -= 8)
            {
                _b.Add((byte)(v >> s));
            }
        }

        public void U64(ulong v)
        {
            Align(8);
            for (var s = 56; s >= 0; s -= 8)
            {
                _b.Add((byte)(v >> s));
            }
        }

        public int Reserve32()
        {
            Align(4);
            var at = _b.Count;
            U32(0);
            return at;
        }

        public void Patch32(int at, uint v)
        {
            for (var i = 0; i < 4; i++)
            {
                _b[at + i] = (byte)(v >> (24 - 8 * i));
            }
        }

        public void Str(string s)
        {
            var bytes = Encoding.UTF8.GetBytes(s);
            U32((uint)bytes.Length);
            _b.AddRange(bytes);
            _b.Add(0);
        }

        public void Sig(string s)
        {
            _b.Add((byte)s.Length);
            _b.AddRange(Encoding.ASCII.GetBytes(s));
            _b.Add(0);
        }
    }
}
