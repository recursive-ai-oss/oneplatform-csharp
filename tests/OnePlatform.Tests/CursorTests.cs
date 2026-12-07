using System.Buffers.Binary;
using System.Runtime.InteropServices;
using OnePlatform.Cocoa;

namespace OnePlatform.Tests;

/// <summary>The pointer shape API that needs no window system: the mapping tables, the Xcursor reader and theme lookup, the headless window.</summary>
[Collection("cursor environment")]
public sealed class CursorTests
{
    private static readonly SystemCursor[] All = Enum.GetValues<SystemCursor>();

    // CSS UI 4 section 5.1 keywords, minus auto and none, which are not shapes.
    private static readonly string[] CssKeywords =
    [
        "default", "context-menu", "help", "pointer", "progress", "wait", "cell", "crosshair", "text", "vertical-text", "alias", "copy", "move",
        "no-drop", "not-allowed", "grab", "grabbing", "all-scroll", "col-resize", "row-resize", "n-resize", "e-resize", "s-resize", "w-resize",
        "ne-resize", "nw-resize", "se-resize", "sw-resize", "ew-resize", "ns-resize", "nesw-resize", "nwse-resize", "zoom-in", "zoom-out",
    ];

    private static readonly int[] Win32Idc = [32512, 32513, 32514, 32515, 32642, 32643, 32644, 32645, 32646, 32648, 32649, 32650, 32651];

    [Fact]
    public void TheEnumCoversEveryCssKeywordOnce()
    {
        var css = All.Select(CursorMaps.Css).ToList();
        Assert.Equal(CssKeywords.Order(StringComparer.Ordinal), css.Order(StringComparer.Ordinal));
        Assert.Equal(css.Count, css.Distinct().Count());
    }

    [Fact]
    public void EveryShapeHasAnEntryOnEveryBackend()
    {
        foreach (var c in All)
        {
            var names = CursorMaps.ThemeNames(c);
            Assert.Equal(CursorMaps.Css(c), names[0]);
            Assert.Equal(names.Length, names.Distinct().Count());
            Assert.InRange(CursorMaps.WaylandShape(c), 1u, 36u);
            Assert.NotEqual(0u, CursorMaps.X11FontGlyph(c));
            Assert.Equal(0u, CursorMaps.X11FontGlyph(c) % 2); // cursorfont.h glyphs come in pairs (shape, mask), so the shape is even
            Assert.Contains(CursorMaps.Win32Resource(c), Win32Idc);
            Assert.False(string.IsNullOrEmpty(CursorMaps.MacSelector(c)));
        }
    }

    [Fact]
    public void WaylandShapesFollowTheProtocolNumbersAndAreDistinct()
    {
        // cursor-shape-v1 numbers the shapes in the order of the CSS keywords, with default = 1.
        Assert.Equal(1u, CursorMaps.WaylandShape(SystemCursor.Default));
        Assert.Equal(4u, CursorMaps.WaylandShape(SystemCursor.PointingHand));
        Assert.Equal(9u, CursorMaps.WaylandShape(SystemCursor.Text));
        Assert.Equal(16u, CursorMaps.WaylandShape(SystemCursor.Grab));
        Assert.Equal(30u, CursorMaps.WaylandShape(SystemCursor.ColResize));
        Assert.Equal(34u, CursorMaps.WaylandShape(SystemCursor.ZoomOut));
        Assert.Equal(All.Length, All.Select(CursorMaps.WaylandShape).Distinct().Count());
    }

    [Fact]
    public void ResizeShapesPointTheRightWayOnEveryBackend()
    {
        Assert.Equal(CursorMaps.Win32Resource(SystemCursor.EResize), CursorMaps.Win32Resource(SystemCursor.WResize));
        Assert.Equal(CursorMaps.Win32Resource(SystemCursor.NeResize), CursorMaps.Win32Resource(SystemCursor.SwResize));
        Assert.Equal(CursorMaps.Win32Resource(SystemCursor.NwResize), CursorMaps.Win32Resource(SystemCursor.SeResize));
        Assert.NotEqual(CursorMaps.Win32Resource(SystemCursor.NeswResize), CursorMaps.Win32Resource(SystemCursor.NwseResize));
        Assert.NotEqual(CursorMaps.X11FontGlyph(SystemCursor.NeswResize), CursorMaps.X11FontGlyph(SystemCursor.NwseResize));
        Assert.Equal("resizeLeftRightCursor", CursorMaps.MacSelector(SystemCursor.ColResize));
        Assert.Equal("IBeamCursor", CursorMaps.MacSelector(SystemCursor.Text));
    }

    [Fact]
    public void AHeadlessWindowRecordsTheShapeAndSaysItShowsNone()
    {
        using var app = PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.Headless, EnableGamepadDevices = false });
        var window = app.CreateWindow();
        Assert.Equal(SystemCursor.Default, window.Cursor);
        Assert.False(window.CursorShapesSupported);
        window.SetCursor(SystemCursor.Text);
        Assert.Equal(SystemCursor.Text, window.Cursor);

        // The shape composes with hiding: hiding does not forget it.
        window.SetCursorHidden(true);
        Assert.Equal(SystemCursor.Text, window.Cursor);
        window.SetCursorHidden(false);
        Assert.Equal(SystemCursor.Text, window.Cursor);
        Assert.Throws<ArgumentOutOfRangeException>(() => window.SetCursor((SystemCursor)999));
        Assert.Equal(SystemCursor.Text, window.Cursor);
    }

    private static byte[] TestFile() => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "testdata", "cursor", "test-cursor.xcur"));

    [Fact]
    public void AnXcursorFileYieldsTheImageNearestTheWantedSizeAndItsFirstFrame()
    {
        var small = XcursorFile.Parse(TestFile(), 16);
        Assert.NotNull(small);
        Assert.Equal((16, 16, 2, 3, 16), (small.Width, small.Height, small.HotX, small.HotY, small.NominalSize));

        // The first frame of the size is the blue-ramp one: pixel (x, y) = 0xFF000000 | y << 8 | x.
        Assert.Equal(0xFF000000u | (5u << 8) | 9u, small.Pixels[(5 * 16) + 9]);

        var large = XcursorFile.Parse(TestFile(), 30);
        Assert.NotNull(large);
        Assert.Equal((24, 24, 5, 6), (large.Width, large.Height, large.HotX, large.HotY));
        Assert.All(large.Pixels, p => Assert.Equal(0xFF00FF00u, p));

        // 19 is nearer 16 than 24; 20 is a tie that the earlier size wins.
        Assert.Equal(16, XcursorFile.Parse(TestFile(), 19)!.Width);
        Assert.Equal(16, XcursorFile.Parse(TestFile(), 20)!.Width);
        Assert.Equal(24, XcursorFile.Parse(TestFile(), 22)!.Width);
    }

    [Fact]
    public void AMalformedXcursorFileIsRefusedNotThrown()
    {
        var good = TestFile();
        Assert.Null(XcursorFile.Parse([], 24));
        Assert.Null(XcursorFile.Parse("not a cursor file at all"u8, 24));

        // Every truncation either parses (the cut left the wanted image whole) or is null; none throws.
        for (var n = 0; n < good.Length; n += 7)
        {
            _ = XcursorFile.Parse(good.AsSpan(0, n), 16);
        }

        // An image whose size runs past the end of the file.
        var cut = XcursorFile.Parse(good.AsSpan(0, good.Length - 100), 30);
        Assert.Null(cut);

        // A huge table of contents, a hot spot outside the image, and an offset far past the end.
        var many = (byte[])good.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(many.AsSpan(12), uint.MaxValue);
        Assert.Null(XcursorFile.Parse(many, 30));

        // The 24-pixel image is the fourth table entry (after the comment and the two 16-pixel frames); the position is at +8.
        const int Entry24 = 16 + (3 * 12);
        var hot = (byte[])good.Clone();
        var image = (int)BinaryPrimitives.ReadUInt32LittleEndian(hot.AsSpan(Entry24 + 8));
        BinaryPrimitives.WriteUInt32LittleEndian(hot.AsSpan(image + 24), 99);
        Assert.Null(XcursorFile.Parse(hot, 30));
        var far = (byte[])good.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(far.AsSpan(Entry24 + 8), uint.MaxValue);
        Assert.Null(XcursorFile.Parse(far, 30));
    }

    [Fact]
    public void AThemeIsFoundByNameThroughInheritsAndFallsBackToTheArrow()
    {
        var root = Path.Combine(Path.GetTempPath(), "oneplatform-cursor-" + Guid.NewGuid().ToString("N"));
        try
        {
            // "mine" has only the text beam, under its old name; it inherits "base", which has the arrow and the hand.
            Directory.CreateDirectory(Path.Combine(root, "mine", "cursors"));
            Directory.CreateDirectory(Path.Combine(root, "base", "cursors"));
            File.WriteAllText(Path.Combine(root, "mine", "index.theme"), "[Icon Theme]\nName=mine\nInherits=base\n");
            var file = TestFile();
            File.WriteAllBytes(Path.Combine(root, "mine", "cursors", "xterm"), file);
            File.WriteAllBytes(Path.Combine(root, "base", "cursors", "left_ptr"), file);
            File.WriteAllBytes(Path.Combine(root, "base", "cursors", "hand2"), file);
            File.WriteAllBytes(Path.Combine(root, "base", "cursors", "broken"), [1, 2, 3]);

            var theme = new XcursorTheme("mine", [root]);
            Assert.NotNull(theme.Load(SystemCursor.Text, 16));
            Assert.NotNull(theme.Load(SystemCursor.PointingHand, 16));

            // A shape the theme lacks shows the theme's arrow.
            var grab = theme.Load(SystemCursor.Grab, 16);
            Assert.NotNull(grab);

            // No theme files at all: null, and the caller draws the built-in arrow, which has pixels and a hot spot inside the picture.
            var empty = new XcursorTheme("nothing", [Path.Combine(root, "missing")]);
            Assert.Null(empty.Load(SystemCursor.Text, 24));
            foreach (var scale in new[] { 1, 2, 3 })
            {
                var arrow = BuiltInCursor.Arrow(scale);
                Assert.Contains(arrow.Pixels, p => p != 0);
                Assert.InRange(arrow.HotX, 0, arrow.Width - 1);
                Assert.Equal(arrow.Width * arrow.Height, arrow.Pixels.Length);
            }
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void AThemeNameThatClimbsOutOfTheIconDirectoryIsIgnored()
    {
        var root = Path.Combine(Path.GetTempPath(), "oneplatform-cursor-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "icons"));
            Directory.CreateDirectory(Path.Combine(root, "cursors"));
            File.WriteAllBytes(Path.Combine(root, "cursors", "left_ptr"), TestFile());
            var theme = new XcursorTheme("..", [Path.Combine(root, "icons")]);
            Assert.Null(theme.Load(SystemCursor.Default, 16));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void EveryShapeResolvesToASharedNSCursorWithoutOpeningAWindow()
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS(), "needs macOS");

        // AppKit's class cursors need the framework loaded, not an app or a window.
        _ = NativeLibrary.Load("/System/Library/Frameworks/AppKit.framework/AppKit");
        var cls = ObjC.Class("NSCursor");
        Assert.NotEqual(0, cls);

        // A process with no window-server session (a remote shell, a service) gets no cursor objects from AppKit at all.
        var arrow = ObjC.Send(cls, "arrowCursor");
        Console.WriteLine($"NSCursor class 0x{cls:X}, arrowCursor 0x{arrow:X}");
        Assert.SkipUnless(arrow != 0, "AppKit gives no cursor objects without a window-server session");
        var seen = new Dictionary<SystemCursor, nint>();
        foreach (var c in All)
        {
            var cursor = CocoaCursors.Resolve(c);
            Assert.NotEqual(0, cursor);
            Assert.Equal(cursor, CocoaCursors.Resolve(c)); // NSCursor's class cursors are shared objects
            seen[c] = cursor;
            Console.WriteLine($"NSCursor {c}: 0x{cursor:X} ({CursorMaps.MacSelector(c)})");
        }

        // The named ones are the class cursors themselves, and the shapes that differ on screen are different objects.
        Assert.Equal(ObjC.Send(cls, "IBeamCursor"), seen[SystemCursor.Text]);
        Assert.Equal(ObjC.Send(cls, "pointingHandCursor"), seen[SystemCursor.PointingHand]);
        Assert.Equal(ObjC.Send(cls, "closedHandCursor"), seen[SystemCursor.Grabbing]);
        Assert.Equal(ObjC.Send(cls, "resizeLeftRightCursor"), seen[SystemCursor.ColResize]);
        Assert.Equal(ObjC.Send(cls, "arrowCursor"), seen[SystemCursor.Default]);
        Assert.NotEqual(seen[SystemCursor.Text], seen[SystemCursor.Default]);
        Assert.NotEqual(seen[SystemCursor.ColResize], seen[SystemCursor.RowResize]);
    }
}
