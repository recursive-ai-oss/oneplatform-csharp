using System.Diagnostics;
using OnePlatform.DBus;

// Mutation fuzzer for the D-Bus message reader. The reader parses bytes from a peer, so the only acceptable outcomes for any input are
// a message or a DBusProtocolException, in bounded time. Anything else is written to the crash directory and fails the run.
//
//   dotnet run -c Release --project tests/OnePlatform.DBusFuzz -- <seconds> [crash-directory] [seed]
var seconds = args.Length > 0 ? int.Parse(args[0], System.Globalization.CultureInfo.InvariantCulture) : 60;
var crashDir = args.Length > 1 ? args[1] : Path.Combine(Path.GetTempPath(), "dbus-fuzz-crashes");
var seed = args.Length > 2 ? int.Parse(args[2], System.Globalization.CultureInfo.InvariantCulture) : Environment.TickCount;
Directory.CreateDirectory(crashDir);
Console.WriteLine($"fuzzing for {seconds}s, seed {seed}");

var rng = new Random(seed);
var seeds = Seeds().ToArray();
long runs = 0, parsed = 0, rejected = 0, failures = 0;
var clock = Stopwatch.StartNew();
while (clock.Elapsed.TotalSeconds < seconds)
{
    var input = Mutate(seeds[rng.Next(seeds.Length)], rng, seeds);
    runs++;
    var one = Stopwatch.StartNew();
    try
    {
        try
        {
            var total = input.Length >= 16 ? DBusMessage.FrameLength(input) : -1;
            _ = total;
            var m = DBusMessage.Parse(input);
            parsed++;
            // What was accepted must survive being written and read again.
            var again = DBusMessage.Parse(m.Serialize());
            if (again.BodySignature != m.BodySignature || again.Body.Count != m.Body.Count
                || !again.Body.Zip(m.Body).All(p => DBusValue.DeepEquals(p.First, p.Second)))
            {
                throw new InvalidOperationException("accepted message changed after a write/read round trip");
            }
        }
        catch (DBusProtocolException)
        {
            rejected++;
        }
    }
    catch (Exception e)
    {
        failures++;
        var file = Path.Combine(crashDir, "crash-" + failures + ".bin");
        File.WriteAllBytes(file, input);
        Console.WriteLine($"FAIL {e.GetType().Name}: {e.Message} -> {file}");
        if (failures <= 2)
        {
            Console.WriteLine(e.StackTrace);
        }
    }

    if (one.ElapsedMilliseconds > 2000)
    {
        failures++;
        File.WriteAllBytes(Path.Combine(crashDir, "slow-" + failures + ".bin"), input);
        Console.WriteLine("FAIL input took " + one.ElapsedMilliseconds + " ms");
    }
}

Console.WriteLine($"runs {runs}, accepted {parsed}, rejected {rejected}, failures {failures}");
return failures == 0 ? 0 : 1;

static byte[] Mutate(byte[] seed, Random rng, byte[][] all)
{
    var b = (byte[])seed.Clone();
    var rounds = 1 + rng.Next(4);
    for (var r = 0; r < rounds; r++)
    {
        switch (rng.Next(8))
        {
            case 0: b[rng.Next(b.Length)] ^= (byte)(1 << rng.Next(8)); break;
            case 1: b[rng.Next(b.Length)] = (byte)rng.Next(256); break;
            case 2: b = b[..rng.Next(b.Length + 1)]; if (b.Length == 0) { b = new byte[1]; } break;
            case 3:
                // A hostile length: write an interesting 32-bit value somewhere.
                var values = new uint[] { 0, 1, 0xFF, 0x10000, 0x7FFFFFFF, 0x80000000, 0xFFFFFFFF, 0x4000000, 0x4000001 };
                var v = values[rng.Next(values.Length)];
                var at = rng.Next(Math.Max(1, b.Length - 3));
                for (var i = 0; i < 4 && at + i < b.Length; i++)
                {
                    b[at + i] = (byte)(v >> (8 * i));
                }

                break;
            case 4:
                var pos = rng.Next(b.Length + 1);
                var ins = new byte[1 + rng.Next(16)];
                rng.NextBytes(ins);
                b = b[..pos].Concat(ins).Concat(b[pos..]).ToArray();
                break;
            case 5:
                var other = all[rng.Next(all.Length)];
                var cut = rng.Next(Math.Min(b.Length, other.Length) + 1);
                b = b[..cut].Concat(other[cut..]).ToArray();
                break;
            case 6:
                // Flip the declared byte order: the same bytes read the other way round.
                b[0] = b[0] == (byte)'l' ? (byte)'B' : (byte)'l';
                break;
            default:
                var from = rng.Next(b.Length);
                var len = rng.Next(Math.Min(32, b.Length - from) + 1);
                b = b[..from].Concat(b[(from + len)..]).ToArray();
                if (b.Length == 0) { b = new byte[1]; }
                break;
        }
    }

    return b;
}

static IEnumerable<byte[]> Seeds()
{
    string[] names = ["p"];
    DBusValue[] everything =
    {
        DBusValue.FromByte(1), DBusValue.FromBoolean(true), DBusValue.FromInt16(-2), DBusValue.FromUInt16(3), DBusValue.FromInt32(-4),
        DBusValue.FromUInt32(5), DBusValue.FromInt64(-6), DBusValue.FromUInt64(7), DBusValue.FromDouble(8.5), DBusValue.FromString("text ☃"),
        DBusValue.FromObjectPath("/a/b"), DBusValue.FromTypeSignature("a{sv}"), DBusValue.FromUnixFd(1),
        DBusValue.FromVariant(DBusValue.FromStruct(DBusValue.FromInt32(1), DBusValue.FromString("x"))),
        DBusValue.FromArray("i", new[] { DBusValue.FromInt32(1), DBusValue.FromInt32(2) }),
        DBusValue.FromArray("s", Array.Empty<DBusValue>()),
        DBusValue.FromBytes(new byte[] { 1, 2, 3 }),
        DBusValue.FromOptions(new KeyValuePair<string, DBusValue>[]
        {
            new("a", DBusValue.FromInt32(1)),
            new("b", DBusValue.FromStrings(names)),
            new("c", DBusValue.FromOptions(new KeyValuePair<string, DBusValue>[] { new("d", DBusValue.FromBoolean(false)) })),
        }),
        DBusValue.FromStruct(DBusValue.FromByte(1), DBusValue.FromArray("(yy)", new[] { DBusValue.FromStruct(DBusValue.FromByte(2), DBusValue.FromByte(3)) })),
    };
    var call = DBusMessage.MethodCall("org.example.Svc", "/obj", "org.example.I", "M", everything);
    call.Serial = 1;
    yield return call.Serialize();
    var sig = DBusMessage.Signal("/p", "org.example.I", "S", DBusValue.FromString("x"), DBusValue.FromOptions(new KeyValuePair<string, DBusValue>[] { new("k", DBusValue.FromUInt32(1)) }));
    sig.Serial = 2;
    sig.Sender = ":1.5";
    yield return sig.Serialize();
    var err = DBusMessage.ErrorTo(new DBusMessage(DBusMessageType.MethodCall) { Serial = 9, Sender = ":1.2" }, "org.example.Error.X", "bad");
    err.Serial = 3;
    yield return err.Serialize();
    var ret = DBusMessage.ReplyTo(new DBusMessage(DBusMessageType.MethodCall) { Serial = 9 }, DBusValue.FromUInt32(1));
    ret.Serial = 4;
    yield return ret.Serialize();
    var empty = DBusMessage.MethodCall(null, "/", null, "Ping");
    empty.Serial = 5;
    yield return empty.Serialize();
}
