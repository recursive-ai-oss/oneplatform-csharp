using System.IO.Compression;
using OnePlatform.DBus;
using OnePlatform.Shell;
using OnePlatform.SystemDesktop;
using OnePlatform.Tests.DBus;

namespace OnePlatform.Tests;

/// <summary>The parts of system-wide input and display capture that need no display: tables, the PNG reader, the portal conversations against a stand-in portal, and the typed errors.</summary>
public sealed class SystemDesktopPortableTests : IClassFixture<PrivateBus>
{
    private const string RemoteDesktop = "org.freedesktop.portal.RemoteDesktop";
    private readonly PrivateBus _bus;

    public SystemDesktopPortableTests(PrivateBus bus) => _bus = bus;

    [Theory]
    [InlineData(Key.A, 30)]
    [InlineData(Key.Enter, 28)]
    [InlineData(Key.LeftShift, 42)]
    [InlineData(Key.ArrowLeft, 105)]
    [InlineData(Key.Space, 57)]
    public void KeysMapToLinuxCodes(Key key, int evdev) => Assert.Equal(evdev, KeyCodes.Evdev(key));

    [Theory]
    [InlineData(92, Key.Convert)]
    [InlineData(93, Key.KanaMode)]
    [InlineData(94, Key.NonConvert)]
    [InlineData(122, Key.Lang1)]
    [InlineData(123, Key.Lang2)]
    public void JapaneseAndKoreanKeysAreKnownOnLinux(int evdev, Key key) => Assert.Equal(key, KeyTables.FromEvdev(evdev));

    [Fact]
    public void EveryKeyTheLinuxTableKnowsRoundTrips()
    {
        for (var code = 1; code < 256; code++)
        {
            var key = KeyTables.FromEvdev(code);
            if (key != Key.Unknown)
            {
                Assert.Equal(key, KeyTables.FromEvdev(KeyCodes.Evdev(key)));
            }
        }
    }

    [Theory]
    [InlineData(Key.A, 0x1E, false)]
    [InlineData(Key.Enter, 0x1C, false)]
    [InlineData(Key.ArrowLeft, 0x4B, true)]
    [InlineData(Key.RightControl, 0x1D, true)]
    [InlineData(Key.Delete, 0x53, true)]
    public void KeysMapToWindowsScanCodes(Key key, int scan, bool extended)
    {
        Assert.True(KeyCodes.TryWindowsScan(key, out var s, out var e));
        Assert.Equal((scan, extended), (s, e));
    }

    [Theory]
    [InlineData(Key.A, 0)]
    [InlineData(Key.Enter, 0x24)]
    [InlineData(Key.Space, 0x31)]
    [InlineData(Key.ArrowLeft, 0x7B)]
    public void KeysMapToMacCodes(Key key, int code) => Assert.Equal(code, KeyCodes.Mac(key));

    [Fact]
    public void UnknownKeysHaveNoCodes()
    {
        Assert.Equal(-1, KeyCodes.Evdev(Key.Unknown));
        Assert.False(KeyCodes.TryWindowsScan(Key.Unknown, out _, out _));
    }

    [Theory]
    [InlineData(0, 0, 1920, 17)]
    [InlineData(1919, 0, 1920, 65518)]
    [InlineData(-1920, -1920, 3840, 8)] // a desktop whose left monitor has negative x: its first pixel is the start of the range
    public void WindowsAbsolutePositionsAimAtThePixelsMiddle(int value, int origin, int extent, int expected)
    {
        var n = WindowsSystemInput.Normalize(value, origin, extent);
        Assert.InRange(n, 0, 65535);
        Assert.Equal(expected, n);
    }

    [Fact]
    public void WindowsAbsolutePositionsOutsideTheDesktopStayOnIt()
    {
        Assert.Equal(WindowsSystemInput.Normalize(0, 0, 100), WindowsSystemInput.Normalize(-50, 0, 100));
        Assert.Equal(WindowsSystemInput.Normalize(99, 0, 100), WindowsSystemInput.Normalize(500, 0, 100));
    }

    private static ScreenshotImage Gradient(int w, int h)
    {
        var px = new byte[w * h * 4];
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                var i = (y * w + x) * 4;
                px[i] = (byte)(x * 7);
                px[i + 1] = (byte)(y * 11);
                px[i + 2] = (byte)(x + y);
                px[i + 3] = 255;
            }
        }

        return new ScreenshotImage(w, h, px);
    }

    [Fact]
    public void ThePngWeWriteReadsBack()
    {
        var image = Gradient(37, 19);
        var back = PngReader.Decode(image.ToPng());
        Assert.Equal((37, 19), (back.Width, back.Height));
        Assert.True(image.Pixels.Span.SequenceEqual(back.Pixels.Span));
    }

    // Writes an RGB PNG with a chosen filter on every row, the way other encoders (a desktop's screenshot tool) do.
    private static byte[] FilteredPng(ScreenshotImage image, byte filter, int depth = 8, int colorType = 2)
    {
        var w = image.Width;
        var h = image.Height;
        var bytes = depth / 8;
        var channels = colorType == 6 ? 4 : 3;
        var bpp = channels * bytes;
        var stride = w * bpp;
        var plain = new byte[h][];
        for (var y = 0; y < h; y++)
        {
            plain[y] = new byte[stride];
            for (var x = 0; x < w; x++)
            {
                var s = (y * w + x) * 4;
                var d = x * bpp;
                var rgba = new[] { image.Pixels.Span[s + 2], image.Pixels.Span[s + 1], image.Pixels.Span[s], image.Pixels.Span[s + 3] };
                for (var c = 0; c < channels; c++)
                {
                    plain[y][d + c * bytes] = rgba[c];
                    if (bytes == 2)
                    {
                        plain[y][d + c * bytes + 1] = 0x55; // the low byte is dropped by the reader
                    }
                }
            }
        }

        var raw = new List<byte>();
        for (var y = 0; y < h; y++)
        {
            raw.Add(filter);
            for (var i = 0; i < stride; i++)
            {
                int a = i >= bpp ? plain[y][i - bpp] : 0, b = y > 0 ? plain[y - 1][i] : 0, c = i >= bpp && y > 0 ? plain[y - 1][i - bpp] : 0;
                int predict = filter switch
                {
                    0 => 0,
                    1 => a,
                    2 => b,
                    3 => (a + b) / 2,
                    _ => Paeth(a, b, c),
                };
                raw.Add((byte)(plain[y][i] - predict));
            }
        }

        using var ms = new MemoryStream();
        ms.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        void Chunk(string type, byte[] data)
        {
            var len = new byte[4];
            System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(len, data.Length);
            ms.Write(len);
            ms.Write(System.Text.Encoding.ASCII.GetBytes(type));
            ms.Write(data);
            ms.Write(new byte[4]); // the reader does not check CRCs: a damaged one would show as damaged pixels anyway
        }

        var header = new byte[13];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(header, w);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), h);
        header[8] = (byte)depth;
        header[9] = (byte)colorType;
        Chunk("IHDR", header);
        using var z = new MemoryStream();
        using (var zl = new ZLibStream(z, CompressionLevel.Fastest, true))
        {
            zl.Write(raw.ToArray());
        }

        Chunk("IDAT", z.ToArray());
        Chunk("IEND", []);
        return ms.ToArray();
    }

    private static int Paeth(int a, int b, int c)
    {
        var p = a + b - c;
        int pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
        return pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void EveryPngFilterDecodes(byte filter)
    {
        var image = Gradient(23, 17);
        var back = PngReader.Decode(FilteredPng(image, filter));
        Assert.True(image.Pixels.Span.SequenceEqual(back.Pixels.Span), $"filter {filter}");
    }

    [Fact]
    public void SixteenBitRgbaDecodesToItsHighBytes()
    {
        var image = Gradient(9, 5);
        var back = PngReader.Decode(FilteredPng(image, 4, depth: 16, colorType: 6));
        Assert.True(image.Pixels.Span.SequenceEqual(back.Pixels.Span));
    }

    [Fact]
    public void DamagedPngFilesAreRefusedWithATypedException()
    {
        var good = Gradient(8, 8).ToPng();
        Assert.Throws<InvalidDataException>(() => PngReader.Decode([]));
        Assert.Throws<InvalidDataException>(() => PngReader.Decode(good.AsSpan(0, good.Length / 2)));
        Assert.Throws<InvalidDataException>(() => PngReader.Decode("not a png at all"u8));

        // A header that claims a huge picture must not allocate it.
        var huge = (byte[])good.Clone();
        huge[16] = 0x00; huge[17] = 0x00; huge[18] = 0xFF; huge[19] = 0xFF; // width 65535
        huge[20] = 0x00; huge[21] = 0x00; huge[22] = 0xFF; huge[23] = 0xFF; // height 65535
        Assert.Throws<InvalidDataException>(() => PngReader.Decode(huge));

        // A chunk length that runs past the end.
        var long_ = (byte[])good.Clone();
        long_[8] = 0x7F;
        Assert.Throws<InvalidDataException>(() => PngReader.Decode(long_));
    }

    private static Dictionary<string, DBusValue> Streams(params (uint Node, int X, int Y, int W, int H)[] monitors) => new()
    {
        ["devices"] = DBusValue.FromUInt32(3),
        ["streams"] = DBusValue.FromArray("(ua{sv})", monitors.Select(m => DBusValue.FromStruct(
            DBusValue.FromUInt32(m.Node),
            DBusValue.FromOptions(new KeyValuePair<string, DBusValue>[]
            {
                new("position", DBusValue.FromStruct(DBusValue.FromInt32(m.X), DBusValue.FromInt32(m.Y))),
                new("size", DBusValue.FromStruct(DBusValue.FromInt32(m.W), DBusValue.FromInt32(m.H))),
            })))),
    };

    private static FakePortal RemotePortal(DBusConnection service, Dictionary<string, DBusValue> started)
    {
        var portal = new FakePortal(service);
        portal.AddRequest(RemoteDesktop, "CreateSession", _ => new() { ["session_handle"] = DBusValue.FromString("/org/freedesktop/portal/desktop/session/test/input") });
        portal.AddRequest(RemoteDesktop, "SelectDevices", _ => new());
        portal.AddRequest("org.freedesktop.portal.ScreenCast", "SelectSources", _ => new());
        portal.AddRequest(RemoteDesktop, "Start", _ => started);
        portal.Add(RemoteDesktop, m => m.Member!.StartsWith("Notify", StringComparison.Ordinal) ? Array.Empty<DBusValue>() : null);
        return portal;
    }

    private static List<DBusMessage> Notifications(FakePortal p)
    {
        lock (p.Calls)
        {
            return p.Calls.Where(c => c.Member!.StartsWith("Notify", StringComparison.Ordinal)).ToList();
        }
    }

    [Fact]
    public async Task ThePortalPathSendsPointerButtonsWheelKeysAndText()
    {
        Assert.SkipUnless(_bus.Address is not null, "dbus-daemon is not installed");
        using var service = _bus.Connect();
        using var portal = RemotePortal(service, Streams((41, 0, 0, 1920, 1080), (42, 1920, 0, 1280, 720)));
        using var client = _bus.Connect();
        using var input = await SystemInput.OpenAsync(new SystemInputOptions { Backend = SystemInputBackend.RemoteDesktopPortal, Connection = client }, TestContext.Current.CancellationToken);
        Assert.Equal(SystemInputBackend.RemoteDesktopPortal, input.Backend);

        input.MoveTo(2000, 100); // on the second monitor: stream 42, at (80, 100) within it
        input.MoveBy(-3, 4);
        input.Click(MouseButton.Right);
        input.Scroll(0, 2);
        input.Scroll(-1, 0);
        input.KeyPress(Key.A);
        input.TypeText("hé€");

        var n = Notifications(portal);
        var summary = n.Select(m => m.Member + "(" + string.Join(",", m.Body.Skip(2).Select(b => b.ToString())) + ")").ToList();
        Assert.Equal("NotifyPointerMotionAbsolute", n[0].Member);
        Assert.Equal(42u, n[0].Body[2].GetUInt32());
        Assert.Equal(80.0, n[0].Body[3].GetDouble());
        Assert.Equal(100.0, n[0].Body[4].GetDouble());
        Assert.Equal("NotifyPointerMotion", n[1].Member);
        Assert.Equal((-3.0, 4.0), (n[1].Body[2].GetDouble(), n[1].Body[3].GetDouble()));
        Assert.Equal(("NotifyPointerButton", 0x111, 1u), (n[2].Member, n[2].Body[2].GetInt32(), n[2].Body[3].GetUInt32()));
        Assert.Equal(("NotifyPointerButton", 0x111, 0u), (n[3].Member, n[3].Body[2].GetInt32(), n[3].Body[3].GetUInt32()));
        Assert.Equal(("NotifyPointerAxisDiscrete", 0u, 2), (n[4].Member, n[4].Body[2].GetUInt32(), n[4].Body[3].GetInt32()));
        Assert.Equal(("NotifyPointerAxisDiscrete", 1u, -1), (n[5].Member, n[5].Body[2].GetUInt32(), n[5].Body[3].GetInt32()));
        Assert.Equal(("NotifyKeyboardKeycode", 30, 1u), (n[6].Member, n[6].Body[2].GetInt32(), n[6].Body[3].GetUInt32()));
        Assert.Equal(("NotifyKeyboardKeycode", 30, 0u), (n[7].Member, n[7].Body[2].GetInt32(), n[7].Body[3].GetUInt32()));
        // h, é (Latin-1: its own code point), € (Unicode keysym 0x01000000 + code point), each pressed then released
        var keysyms = n.Skip(8).Where(m => m.Body[3].GetUInt32() == 1).Select(m => m.Body[2].GetInt32()).ToArray();
        Assert.Equal(new[] { 'h', 'é', 0x01000000 + '€' }.Select(c => (int)c).ToArray(), keysyms);
        Assert.True(summary.Count == 8 + 6, string.Join(" ", summary));
    }

    [Fact]
    public async Task AbsoluteMovesOutsideTheSharedMonitorsAreRefusedAndRelativeOnesWork()
    {
        Assert.SkipUnless(_bus.Address is not null, "dbus-daemon is not installed");
        using var service = _bus.Connect();
        using var portal = RemotePortal(service, Streams((7, 0, 0, 100, 100)));
        using var client = _bus.Connect();
        using var input = await SystemInput.OpenAsync(new SystemInputOptions { Backend = SystemInputBackend.RemoteDesktopPortal, Connection = client }, TestContext.Current.CancellationToken);
        var e = Assert.Throws<ShellUnavailableException>(() => input.MoveTo(500, 500));
        Assert.Contains("outside the monitors", e.Message);
        input.MoveBy(1, 1);
        Assert.Single(Notifications(portal));
    }

    [Fact]
    public async Task DecliningThePortalDialogIsAPermissionError()
    {
        Assert.SkipUnless(_bus.Address is not null, "dbus-daemon is not installed");
        using var service = _bus.Connect();
        using var portal = RemotePortal(service, Streams());
        portal.ResponseCode = 1; // the user pressed Cancel
        using var client = _bus.Connect();
        var e = await Assert.ThrowsAsync<OsPermissionException>(() => SystemInput.OpenAsync(new SystemInputOptions { Backend = SystemInputBackend.RemoteDesktopPortal, Connection = client }, TestContext.Current.CancellationToken));
        Assert.Equal("Remote desktop access", e.Permission);
        Assert.Contains("System-wide input", e.Message);
    }

    [Fact]
    public async Task ADesktopWithoutThePortalSaysSo()
    {
        Assert.SkipUnless(_bus.Address is not null, "dbus-daemon is not installed");
        using var client = _bus.Connect();
        var e = await Assert.ThrowsAsync<ShellUnavailableException>(() => SystemInput.OpenAsync(new SystemInputOptions { Backend = SystemInputBackend.RemoteDesktopPortal, Connection = client }, TestContext.Current.CancellationToken));
        Assert.IsNotType<OsPermissionException>(e);
        Assert.Contains("RemoteDesktop portal", e.Message);
    }

    [Fact]
    public async Task ThePortalScreenshotIsDecodedAndItsFileRemoved()
    {
        Assert.SkipUnless(_bus.Address is not null, "dbus-daemon is not installed");
        var image = Gradient(64, 32);
        var path = Path.Combine(Path.GetTempPath(), "oneplatform-shot-" + Guid.NewGuid().ToString("N") + ".png");
        File.WriteAllBytes(path, FilteredPng(image, 4)); // a filtered PNG, as a real screenshot tool writes
        using var service = _bus.Connect();
        using var portal = new FakePortal(service);
        portal.AddRequest("org.freedesktop.portal.Screenshot", "Screenshot", _ => new() { ["uri"] = DBusValue.FromString(new Uri(path).AbsoluteUri) });
        using var client = _bus.Connect();
        var options = new ScreenCaptureOptions { Backend = ScreenCaptureBackend.ScreenshotPortal, Connection = client };

        Assert.Equal(new DisplayInfo(0, "desktop", default, true, 1), Assert.Single(ScreenCapture.GetDisplays(options)));
        var shot = await ScreenCapture.CaptureDisplayAsync(0, options, TestContext.Current.CancellationToken);
        Assert.Equal((64, 32), (shot.Width, shot.Height));
        Assert.True(image.Pixels.Span.SequenceEqual(shot.Pixels.Span));
        Assert.False(File.Exists(path), "the portal's file should be removed once read");
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => ScreenCapture.CaptureDisplayAsync(3, options, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ACancelledPortalScreenshotIsAPermissionError()
    {
        Assert.SkipUnless(_bus.Address is not null, "dbus-daemon is not installed");
        using var service = _bus.Connect();
        using var portal = new FakePortal(service) { ResponseCode = 1 };
        portal.AddRequest("org.freedesktop.portal.Screenshot", "Screenshot", _ => new());
        using var client = _bus.Connect();
        var e = await Assert.ThrowsAsync<OsPermissionException>(() => ScreenCapture.CaptureDisplayAsync(0, new ScreenCaptureOptions { Backend = ScreenCaptureBackend.ScreenshotPortal, Connection = client }, TestContext.Current.CancellationToken));
        Assert.Equal("Screenshot", e.Permission);
    }

    [Fact]
    public async Task ABackendThatBelongsToAnotherSystemIsATypedError()
    {
        if (!OperatingSystem.IsWindows())
        {
            await Assert.ThrowsAsync<ShellUnavailableException>(() => SystemInput.OpenAsync(new SystemInputOptions { Backend = SystemInputBackend.Windows }, TestContext.Current.CancellationToken));
            Assert.Throws<ShellUnavailableException>(() => ScreenCapture.GetDisplays(new ScreenCaptureOptions { Backend = ScreenCaptureBackend.Windows }));
        }

        if (!OperatingSystem.IsMacOS())
        {
            await Assert.ThrowsAsync<ShellUnavailableException>(() => SystemInput.OpenAsync(new SystemInputOptions { Backend = SystemInputBackend.Quartz }, TestContext.Current.CancellationToken));
            Assert.Throws<ShellUnavailableException>(() => ScreenCapture.GetDisplays(new ScreenCaptureOptions { Backend = ScreenCaptureBackend.Quartz }));
        }
    }
}
