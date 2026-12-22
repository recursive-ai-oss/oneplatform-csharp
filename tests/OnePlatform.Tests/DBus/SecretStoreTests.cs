using System.Diagnostics;
using System.Numerics;
using System.Security.Cryptography;
using OnePlatform.DBus;
using OnePlatform.Shell;

namespace OnePlatform.Tests.DBus;

/// <summary>
/// A Secret Service written from the freedesktop specification (version 0.2): sessions in "plain" and in the Diffie-Hellman encrypted
/// form, one collection that can be locked behind a prompt, items found by attributes. It keeps what clients store in memory.
/// </summary>
internal sealed class FakeSecretService : IDisposable
{
    private const string Root = "/org/freedesktop/secrets";
    private const string Collection = Root + "/collection/login";
    private readonly DBusConnection _c;
    private readonly Dictionary<string, byte[]?> _sessionKeys = new();
    private readonly List<StoredItem> _items = new();
    private int _next;

    public FakeSecretService(DBusConnection c, bool locked = false, bool hasDefault = true, bool offerDh = true)
    {
        _c = c;
        Locked = locked;
        HasDefault = hasDefault;
        OfferDh = offerDh;
        c.RequestName("org.freedesktop.secrets");
        c.Export(Root, new FakeInterface("org.freedesktop.Secret.Service", Service));
        c.Export(Collection, new FakeInterface("org.freedesktop.Secret.Collection", CollectionCall));
    }

    public bool Locked { get; private set; }

    public bool HasDefault { get; private set; }

    public bool OfferDh { get; }

    /// <summary>When true the user dismisses the unlock prompt.</summary>
    public bool DismissPrompts { get; set; }

    /// <summary>When true the prompt is shown but the user never answers it.</summary>
    public bool SilentPrompts { get; set; }

    public ManualResetEventSlim PromptShown { get; } = new();

    public ManualResetEventSlim PromptDismissed { get; } = new();

    public int Prompts { get; private set; }

    public string? LastAlgorithm { get; private set; }

    public IReadOnlyList<StoredItem> Items => _items;

    public sealed record StoredItem(string Path, Dictionary<string, string> Attributes, byte[] Value, string ContentType, string Label);

    private DBusValue[]? Service(DBusMessage m)
    {
        switch (m.Member)
        {
            case "OpenSession":
            {
                LastAlgorithm = m.Body[0].GetString();
                var path = Root + "/session/s" + ++_next;
                if (LastAlgorithm == "plain")
                {
                    _sessionKeys[path] = null;
                    Export(path, "org.freedesktop.Secret.Session", _ => Array.Empty<DBusValue>());
                    return new[] { DBusValue.FromVariant(DBusValue.FromString("")), DBusValue.FromObjectPath(path) };
                }

                if (!OfferDh)
                {
                    throw new DBusErrorException("org.freedesktop.DBus.Error.NotSupported", "algorithm not supported");
                }

                using var server = new SecretServiceBackend.DhKeyPair();
                _sessionKeys[path] = server.DeriveKey(m.Body[1].GetVariant().GetBytes());
                Export(path, "org.freedesktop.Secret.Session", _ => Array.Empty<DBusValue>());
                return new[] { DBusValue.FromVariant(DBusValue.FromBytes(server.PublicKey)), DBusValue.FromObjectPath(path) };
            }

            case "ReadAlias":
                return new[] { DBusValue.FromObjectPath(HasDefault ? Collection : "/") };
            case "CreateCollection":
                HasDefault = true;
                return new[] { DBusValue.FromObjectPath(Collection), DBusValue.FromObjectPath("/") };
            case "Unlock":
                if (!Locked)
                {
                    return new[] { m.Body[0], DBusValue.FromObjectPath("/") };
                }

                return new[] { DBusValue.FromArray("o", Array.Empty<DBusValue>()), DBusValue.FromObjectPath(UnlockPrompt()) };
        }

        return null;
    }

    private string UnlockPrompt()
    {
        var path = Root + "/prompt/p" + ++_next;
        Export(path, "org.freedesktop.Secret.Prompt", m =>
        {
            if (m.Member == "Dismiss")
            {
                PromptDismissed.Set();
            }

            if (m.Member == "Prompt")
            {
                Prompts++;
                PromptShown.Set();
                if (SilentPrompts)
                {
                    return Array.Empty<DBusValue>();
                }

                if (!DismissPrompts)
                {
                    Locked = false;
                }

                _c.EmitSignal(path, "org.freedesktop.Secret.Prompt", "Completed", DBusValue.FromBoolean(DismissPrompts),
                    DBusValue.FromVariant(DBusValue.FromArray("o", DismissPrompts ? Array.Empty<DBusValue>() : new[] { DBusValue.FromObjectPath(Collection) })));
            }

            return Array.Empty<DBusValue>();
        });
        return path;
    }

    private DBusValue[]? CollectionCall(DBusMessage m)
    {
        switch (m.Member)
        {
            case "SearchItems":
            {
                var wanted = Attrs(m.Body[0]);
                var found = _items.Where(i => wanted.All(w => i.Attributes.TryGetValue(w.Key, out var v) && v == w.Value)).Select(i => DBusValue.FromObjectPath(i.Path));
                return new[] { DBusValue.FromArray("o", found) };
            }

            case "CreateItem":
            {
                var props = m.Body[0].GetOptions();
                var attrs = Attrs(props["org.freedesktop.Secret.Item.Attributes"]);
                var secret = m.Body[1].Items;
                var value = Decrypt(secret[0].GetString(), secret[1].GetBytes().ToArray(), secret[2].GetBytes().ToArray());
                _items.RemoveAll(i => m.Body[2].GetBoolean() && i.Attributes.Count == attrs.Count && attrs.All(a => i.Attributes.TryGetValue(a.Key, out var v) && v == a.Value));
                var path = Collection + "/" + ++_next;
                var item = new StoredItem(path, attrs, value, secret[3].GetString(), props["org.freedesktop.Secret.Item.Label"].GetString());
                _items.Add(item);
                Export(path, "org.freedesktop.Secret.Item", im =>
                {
                    switch (im.Member)
                    {
                        case "GetSecret":
                        {
                            var session = im.Body[0].GetString();
                            var (iv, cipher) = Encrypt(session, item.Value);
                            return new[] { DBusValue.FromStruct(DBusValue.FromObjectPath(session), DBusValue.FromBytes(iv), DBusValue.FromBytes(cipher), DBusValue.FromString(item.ContentType)) };
                        }

                        case "Delete":
                            _items.Remove(item);
                            _c.Unexport(path);
                            return new[] { DBusValue.FromObjectPath("/") };
                    }

                    return null;
                });
                return new[] { DBusValue.FromObjectPath(path), DBusValue.FromObjectPath("/") };
            }
        }

        return null;
    }

    private static Dictionary<string, string> Attrs(DBusValue dict) =>
        dict.Items.ToDictionary(e => e.Items[0].GetString(), e => e.Items[1].GetString());

    private byte[] Decrypt(string session, byte[] parameters, byte[] value)
    {
        var key = _sessionKeys[session];
        if (key is null)
        {
            return value;
        }

        using var aes = Aes.Create();
        aes.Key = key;
        return aes.DecryptCbc(value, parameters, PaddingMode.PKCS7);
    }

    private (byte[] Iv, byte[] Cipher) Encrypt(string session, byte[] value)
    {
        var key = _sessionKeys[session];
        if (key is null)
        {
            return (Array.Empty<byte>(), value);
        }

        using var aes = Aes.Create();
        aes.Key = key;
        aes.GenerateIV();
        return (aes.IV, aes.EncryptCbc(value, aes.IV, PaddingMode.PKCS7));
    }

    private void Export(string path, string iface, Func<DBusMessage, DBusValue[]?> call) => _c.Export(path, new FakeInterface(iface, call));

    public void Dispose() => _c.ReleaseName("org.freedesktop.secrets");
}

public sealed class SecretStoreTests : IClassFixture<PrivateBus>
{
    private readonly PrivateBus _bus;

    public SecretStoreTests(PrivateBus bus)
    {
        _bus = bus;
    }

    [Fact]
    public void TheKeyExchangeGroupIsTheOakleyGroupOfRfc2409()
    {
        // 1024 bits, and p and (p-1)/2 both prime (a safe prime), so the group the client computes in is the one the specification names.
        var p = SecretServiceBackend.DhKeyPair.Prime;
        Assert.Equal(1024, p.GetBitLength());
        Assert.True(IsProbablePrime(p));
        Assert.True(IsProbablePrime((p - 1) / 2));
    }

    private static bool IsProbablePrime(BigInteger n)
    {
        var d = n - 1;
        var r = 0;
        while (d.IsEven)
        {
            d >>= 1;
            r++;
        }

        foreach (var a in new BigInteger[] { 2, 3, 5, 7, 11, 13, 17, 19, 23, 29, 31, 37 })
        {
            var x = BigInteger.ModPow(a, d, n);
            if (x == 1 || x == n - 1)
            {
                continue;
            }

            var composite = true;
            for (var i = 1; i < r && composite; i++)
            {
                x = BigInteger.ModPow(x, 2, n);
                composite = x != n - 1;
            }

            if (composite)
            {
                return false;
            }
        }

        return true;
    }

    [Fact]
    public async Task ASecretRoundTripsOverTheEncryptedSession()
    {
        _bus.RequireBus();
        using var desk = _bus.Connect();
        using var service = new FakeSecretService(desk);
        var store = new SecretServiceBackend(_bus.Address);

        Assert.True(await store.IsAvailableAsync(default));
        Assert.Null(await store.GetAsync("app", "alice", default));

        await store.SetAsync("app", "alice", "tok-1 ✓"u8.ToArray(), "text/plain; charset=utf8", default);
        Assert.Equal("tok-1 ✓"u8.ToArray(), await store.GetAsync("app", "alice", default));
        Assert.Equal(SecretServiceBackendAlgorithm, service.LastAlgorithm);

        var item = Assert.Single(service.Items);
        Assert.Equal("app:alice", item.Label);
        Assert.Equal("app", item.Attributes["service"]);
        Assert.Equal("alice", item.Attributes["account"]);

        // The same name replaces the secret; another account is a different one.
        await store.SetAsync("app", "alice", "tok-2"u8.ToArray(), "text/plain; charset=utf8", default);
        await store.SetAsync("app", "bob", new byte[] { 1, 2, 3, 0, 255 }, "application/octet-stream", default);
        Assert.Equal("tok-2"u8.ToArray(), await store.GetAsync("app", "alice", default));
        Assert.Equal(new byte[] { 1, 2, 3, 0, 255 }, await store.GetAsync("app", "bob", default));
        Assert.Equal(2, service.Items.Count);

        Assert.True(await store.DeleteAsync("app", "alice", default));
        Assert.False(await store.DeleteAsync("app", "alice", default));
        Assert.Null(await store.GetAsync("app", "alice", default));
        Assert.NotNull(await store.GetAsync("app", "bob", default));
    }

    private const string SecretServiceBackendAlgorithm = "dh-ietf1024-sha256-aes128-cbc-pkcs7";

    [Fact]
    public async Task APlainSessionIsUsedWhenTheServiceHasNoKeyExchange()
    {
        _bus.RequireBus();
        using var desk = _bus.Connect();
        using var service = new FakeSecretService(desk, offerDh: false);
        var store = new SecretServiceBackend(_bus.Address);

        await store.SetAsync("app", "alice", "plain-token"u8.ToArray(), "text/plain; charset=utf8", default);
        Assert.Equal("plain-token"u8.ToArray(), await store.GetAsync("app", "alice", default));
        Assert.Equal("plain", service.LastAlgorithm);
    }

    [Fact]
    public async Task ALockedStoreIsUnlockedThroughItsPrompt()
    {
        _bus.RequireBus();
        using var desk = _bus.Connect();
        using var service = new FakeSecretService(desk, locked: true);
        var store = new SecretServiceBackend(_bus.Address);

        await store.SetAsync("app", "alice", "t"u8.ToArray(), "application/octet-stream", default);
        Assert.Equal(1, service.Prompts);
        Assert.Equal("t"u8.ToArray(), await store.GetAsync("app", "alice", default));
    }

    [Fact]
    public async Task ADismissedUnlockPromptIsATypedDenial()
    {
        _bus.RequireBus();
        using var desk = _bus.Connect();
        using var service = new FakeSecretService(desk, locked: true) { DismissPrompts = true };
        var store = new SecretServiceBackend(_bus.Address);

        var e = await Assert.ThrowsAsync<SecretStoreException>(() => store.SetAsync("app", "alice", "t"u8.ToArray(), "application/octet-stream", default));
        Assert.Equal(SecretStoreFailure.Denied, e.Failure);
        Assert.Empty(service.Items);
    }

    [Fact]
    public async Task AnUnlockPromptThatIsNeverAnsweredCanBeCancelled()
    {
        _bus.RequireBus();
        using var desk = _bus.Connect();
        using var service = new FakeSecretService(desk, locked: true) { SilentPrompts = true };
        var store = new SecretServiceBackend(_bus.Address);
        using var cts = new CancellationTokenSource();

        var pending = store.GetAsync("app", "alice", cts.Token);
        Assert.True(service.PromptShown.Wait(TimeSpan.FromSeconds(10)));
        Assert.False(pending.IsCompleted);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        // The service is told the user is no longer asked, so its dialog goes away.
        Assert.True(service.PromptDismissed.Wait(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task AMissingDefaultCollectionIsCreatedOnlyWhenStoring()
    {
        _bus.RequireBus();
        using var desk = _bus.Connect();
        using var service = new FakeSecretService(desk, hasDefault: false);
        var store = new SecretServiceBackend(_bus.Address);

        Assert.Null(await store.GetAsync("app", "alice", default));
        Assert.False(await store.DeleteAsync("app", "alice", default));
        Assert.False(service.HasDefault);

        await store.SetAsync("app", "alice", "t"u8.ToArray(), "application/octet-stream", default);
        Assert.True(service.HasDefault);
        Assert.Equal("t"u8.ToArray(), await store.GetAsync("app", "alice", default));
    }

    [Fact]
    public async Task WithoutASecretServiceTheErrorIsTypedAndNothingIsStored()
    {
        _bus.RequireBus();
        var store = new SecretServiceBackend(_bus.Address);

        Assert.False(await store.IsAvailableAsync(default));
        var e = await Assert.ThrowsAsync<ShellUnavailableException>(() => store.SetAsync("app", "alice", "t"u8.ToArray(), "application/octet-stream", default));
        Assert.Equal("Secret storage", e.Service);
        Assert.Contains("org.freedesktop.secrets", e.Message);
        await Assert.ThrowsAsync<ShellUnavailableException>(() => store.GetAsync("app", "alice", default));
    }

    [Fact]
    public async Task WithoutASessionBusTheErrorIsTyped()
    {
        var store = new SecretServiceBackend("unix:path=/nonexistent/oneplatform-bus");
        await Assert.ThrowsAsync<ShellUnavailableException>(() => store.SetAsync("app", "alice", "t"u8.ToArray(), "application/octet-stream", default));
        Assert.False(await store.IsAvailableAsync(default));
    }

    [Fact]
    public async Task AServiceThatSendsAnOutOfRangeKeyIsRefused()
    {
        _bus.RequireBus();
        using var desk = _bus.Connect();
        desk.RequestName("org.freedesktop.secrets");
        desk.Export("/org/freedesktop/secrets", new FakeInterface("org.freedesktop.Secret.Service", m =>
            m.Member == "OpenSession"
                ? new[] { DBusValue.FromVariant(DBusValue.FromBytes(new byte[] { 1 })), DBusValue.FromObjectPath("/org/freedesktop/secrets/session/x") }
                : null));
        var store = new SecretServiceBackend(_bus.Address);

        var e = await Assert.ThrowsAsync<SecretStoreException>(() => store.SetAsync("app", "alice", "t"u8.ToArray(), "application/octet-stream", default));
        Assert.Equal(SecretStoreFailure.Failed, e.Failure);
    }

    [Fact]
    public async Task TheNamesAreChecked()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => SecretStore.SetAsync("", "a", "x"));
        await Assert.ThrowsAsync<ArgumentException>(() => SecretStore.GetAsync("s", "a\0b"));
        await Assert.ThrowsAsync<ArgumentNullException>(() => SecretStore.DeleteAsync("s", null!));
    }

    [Fact]
    public async Task ABrowserHasNoSecretStore()
    {
        var e = await Assert.ThrowsAsync<ShellUnavailableException>(() => new UnavailableSecretBackend().SetAsync("a", "b", Array.Empty<byte>(), "x", default));
        Assert.Equal("Secret storage", e.Service);
    }
}

/// <summary>
/// A real keyring daemon (GNOME Keyring's Secret Service) on a private bus, with its own home and runtime folders and a new login keyring
/// unlocked with a throwaway password, so the client is checked against an implementation other than the one written beside it.
/// Skips when the daemon is not installed.
/// </summary>
public sealed class RealKeyringFixture : IDisposable
{
    private readonly PrivateBus _bus = new();
    private readonly Process? _daemon;
    private readonly string _root;

    public RealKeyringFixture()
    {
        // Short: the daemon's control socket lives under it, and a socket path is limited to about 100 characters.
        _root = Path.Combine(Path.GetTempPath(), "opk-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_root);
        if (!_bus.Available || Which("gnome-keyring-daemon") is not { } exe)
        {
            return;
        }

        var runtime = Path.Combine(_root, "run");
        Directory.CreateDirectory(runtime);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(runtime, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        var info = new ProcessStartInfo(exe, "--foreground --components=secrets --unlock")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var v in new[] { "DISPLAY", "WAYLAND_DISPLAY", "DBUS_SESSION_BUS_ADDRESS", "XDG_RUNTIME_DIR", "XDG_DATA_HOME", "XDG_CONFIG_HOME", "XDG_CACHE_HOME", "XDG_STATE_HOME", "HOME", "GNOME_KEYRING_CONTROL", "SSH_AUTH_SOCK" })
        {
            info.Environment.Remove(v);
        }

        info.Environment["DBUS_SESSION_BUS_ADDRESS"] = _bus.Address!;
        info.Environment["XDG_RUNTIME_DIR"] = runtime;
        info.Environment["HOME"] = _root;
        info.Environment["XDG_DATA_HOME"] = Path.Combine(_root, "data");
        info.Environment["XDG_CONFIG_HOME"] = Path.Combine(_root, "config");
        info.Environment["XDG_CACHE_HOME"] = Path.Combine(_root, "cache");
        info.Environment["XDG_STATE_HOME"] = Path.Combine(_root, "state");
        _daemon = Process.Start(info);
        _daemon!.StandardInput.WriteLine("oneplatform-test-password");
        _daemon.StandardInput.Close();
        using var probe = _bus.Connect();
        var deadline = Stopwatch.StartNew();
        while (deadline.Elapsed < TimeSpan.FromSeconds(15) && !probe.NameHasOwner("org.freedesktop.secrets"))
        {
            Thread.Sleep(100);
        }

        Running = probe.NameHasOwner("org.freedesktop.secrets");
        if (!Running)
        {
            Problem = "gnome-keyring-daemon did not take org.freedesktop.secrets within 15 s; " + (_daemon.HasExited ? "it exited with " + _daemon.ExitCode + ": " + _daemon.StandardError.ReadToEnd() : "it is still running");
        }
    }

    /// <summary>Why an installed daemon did not come up; null when it is not installed or did.</summary>
    public string? Problem { get; }

    public static bool Installed => Which("gnome-keyring-daemon") is not null;

    public string? Address => _bus.Address;

    public bool Running { get; }

    private static string? Which(string name) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "").Split(':', StringSplitOptions.RemoveEmptyEntries).Select(d => Path.Combine(d, name)).FirstOrDefault(File.Exists);

    public void Dispose()
    {
        if (_daemon is { HasExited: false })
        {
            _daemon.Kill();
            _daemon.WaitForExit(5000);
        }

        _daemon?.Dispose();
        _bus.Dispose();
        SessionFolder.Delete(_root);
    }
}

public sealed class RealKeyringTests : IClassFixture<RealKeyringFixture>
{
    private readonly RealKeyringFixture _keyring;

    public RealKeyringTests(RealKeyringFixture keyring)
    {
        _keyring = keyring;
    }

    [Fact]
    public async Task ASecretRoundTripsThroughGnomeKeyring()
    {
        Assert.SkipUnless(RealKeyringFixture.Installed, "gnome-keyring-daemon is not installed here; a daemon that is installed but does not start fails the test below");
        Assert.True(_keyring.Running, _keyring.Problem);
        var store = new SecretServiceBackend(_keyring.Address);

        Assert.True(await store.IsAvailableAsync(default));
        Assert.Null(await store.GetAsync("oneplatform-test", "alice", default));
        await store.SetAsync("oneplatform-test", "alice", "tok-€-1"u8.ToArray(), "text/plain; charset=utf8", default);
        Assert.Equal("tok-€-1"u8.ToArray(), await store.GetAsync("oneplatform-test", "alice", default));
        await store.SetAsync("oneplatform-test", "alice", new byte[] { 0, 1, 2, 255 }, "application/octet-stream", default);
        Assert.Equal(new byte[] { 0, 1, 2, 255 }, await store.GetAsync("oneplatform-test", "alice", default));
        Assert.True(await store.DeleteAsync("oneplatform-test", "alice", default));
        Assert.False(await store.DeleteAsync("oneplatform-test", "alice", default));
        Assert.Null(await store.GetAsync("oneplatform-test", "alice", default));
    }
}
