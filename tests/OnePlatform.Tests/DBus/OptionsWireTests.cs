using System.Buffers.Binary;
using System.Text;
using OnePlatform.DBus;
using OnePlatform.Shell;

namespace OnePlatform.Tests.DBus;

/// <summary>
/// Reads the marshalled bytes directly, as the D-Bus specification lays them out, so that our own reader cannot agree with our own
/// writer about a wrong type. A dictionary entry's key is a string (length, bytes, NUL) and the variant after it starts with its
/// signature (length byte, characters, NUL).
/// </summary>
internal static class WireFormat
{
    public static void AssertEntry(byte[] message, string key, string signature)
    {
        var length = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(length, key.Length);
        byte[] head = [.. length, .. Encoding.ASCII.GetBytes(key), 0];
        var at = message.AsSpan().IndexOf(head);
        Assert.True(at >= 0, $"no entry '{key}' in the message");
        var variant = message.AsSpan(at + head.Length);
        Assert.Equal(signature, Encoding.ASCII.GetString(variant.Slice(1, variant[0])));
    }

    public static byte[] Marshal(params DBusValue[] body) =>
        new DBusMessage(DBusMessageType.MethodCall) { Serial = 1, Path = "/a", Member = "M", Body = body }.Serialize();
}

/// <summary>A property of type <c>v</c> keeps both variants in <c>GetAll</c>, the entry's and its own, as <c>Get</c> does.</summary>
public sealed class VariantPropertyTests(PrivateBus bus) : IClassFixture<PrivateBus>
{
    private sealed class Handler() : DBusInterfaceHandler("org.example.V")
    {
        public override string IntrospectionXml => "<interface name=\"org.example.V\"><property name=\"Any\" type=\"v\" access=\"read\"/></interface>";

        public override DBusValue[]? HandleMethodCall(DBusMessage message) => null;

        public override IReadOnlyDictionary<string, DBusValue> GetAllProperties() =>
            new Dictionary<string, DBusValue> { ["Any"] = DBusValue.FromVariant(DBusValue.FromInt32(1)) };
    }

    [Fact]
    public async Task GetAllDoesNotTakeThePropertysOwnVariantForTheEntrys()
    {
        using var server = bus.Connect();
        using var client = bus.Connect();
        server.Export("/v", new Handler());
        var reply = await client.CallAsync(server.UniqueName, "/v", "org.freedesktop.DBus.Properties", "GetAll", DBusValue.FromString("org.example.V"));
        WireFormat.AssertEntry(reply.Serialize(), "Any", "v");
    }
}

/// <summary>The types that the portal specifications give each option, as they go out.</summary>
public sealed class OptionsWireTests
{
    [Fact]
    public void TheBackgroundPortalOptionsHaveTheSpecifiedTypes()
    {
        var o = new AutostartOptions { AppId = "org.example.Notes", Name = "Notes", Arguments = ["--minimized"] };
        var wire = WireFormat.Marshal(Autostart.BackgroundOptions(o, "/app/bin/notes", true, "token1"));
        WireFormat.AssertEntry(wire, "handle_token", "s");
        WireFormat.AssertEntry(wire, "reason", "s");
        WireFormat.AssertEntry(wire, "autostart", "b");
        WireFormat.AssertEntry(wire, "commandline", "as");
    }

    [Fact]
    public void TheCameraPortalOptionsHaveTheSpecifiedTypes() =>
        WireFormat.AssertEntry(WireFormat.Marshal(DesktopPermissions.CameraOptions("token1")), "handle_token", "s");

    [Fact]
    public void AValueTheCallerAlreadyWrappedIsNotWrappedAgain()
    {
        var wire = WireFormat.Marshal(DBusValue.FromOptions(
        [
            new("bare", DBusValue.FromString("a")),
            new("wrapped", DBusValue.FromVariant(DBusValue.FromString("b"))),
            new("nested", DBusValue.FromVariant(DBusValue.FromVariant(DBusValue.FromString("c")))),
        ]));
        WireFormat.AssertEntry(wire, "bare", "s");
        WireFormat.AssertEntry(wire, "wrapped", "s");
        WireFormat.AssertEntry(wire, "nested", "v");
    }
}
