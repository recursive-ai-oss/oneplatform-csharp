using OnePlatform.Cocoa;

namespace OnePlatform.Tests;

/// <summary>
/// The pixel size a window created through <see cref="WindowOptions.SizeInLogicalUnits"/> has on a Mac, measured without showing anything.
/// The application is given the prohibited activation policy (no Dock icon, no menu bar, never frontmost) and the window is built but
/// never ordered in front, so nothing appears on the screen of whoever is logged in. The factor, the points and the backing size come
/// from the same calls the Cocoa backend uses; at a backing scale of 2 a 400 x 300 logical window has 800 x 600 backing pixels.
/// </summary>
[Collection("cocoa")]
public sealed class CocoaScaleTests
{
    [Fact]
    public void ALogicalSizeIsPointsAndTheBackingSizeIsPointsTimesTheBackingScale()
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS(), "needs macOS");
        MainThread.Run(() =>
        {
            ObjC.LoadFrameworks();
            var app = ObjC.Send(ObjC.Class("NSApplication"), "sharedApplication");

            // NSApplicationActivationPolicyProhibited (2).
            Msg.Void(app, ObjC.Sel("setActivationPolicy:"), (nint)2);

            var factor = CocoaWindow.MainScaleFactor();
            const int logicalW = 400, logicalH = 300;
            int pixelsW = (int)Math.Round(logicalW * factor), pixelsH = (int)Math.Round(logicalH * factor);

            // What the window constructor does with a size in pixels: the content rectangle is that many points / the factor.
            var rect = new CGRect { Size = new CGSize { Width = pixelsW / factor, Height = pixelsH / factor } };
            var window = Msg.Obj(ObjC.Send(ObjC.Class("NSWindow"), "alloc"), ObjC.Sel("initWithContentRect:styleMask:backing:defer:"), rect, (nuint)15, (nuint)2, (byte)0);
            Assert.NotEqual(0, window);
            try
            {
                var view = ObjC.Send(window, "contentView");
                var bounds = Msg.Ret<CGRect>(view, ObjC.Sel("bounds"));
                var backing = Msg.Ret<CGRect, CGRect>(view, ObjC.Sel("convertRectToBacking:"), bounds);
                var windowScale = Msg.Dbl(window, ObjC.Sel("backingScaleFactor"));
                Assert.Equal(0, Msg.Flag(window, ObjC.Sel("isVisible")));

                Assert.Equal(logicalW * factor, bounds.Size.Width * windowScale, 0.5);
                Assert.Equal(pixelsW, (int)Math.Round(backing.Size.Width));
                Assert.Equal(pixelsH, (int)Math.Round(backing.Size.Height));

                if (Environment.GetEnvironmentVariable("ONEPLATFORM_TEST_CAPTURE_DIR") is { Length: > 0 } dir)
                {
                    Directory.CreateDirectory(dir);
                    File.WriteAllText(
                        Path.Combine(dir, "cocoa-logical-size.txt"),
                        FormattableString.Invariant($"main screen backing scale {factor}; window backing scale {windowScale}\nlogical {logicalW}x{logicalH} -> points {bounds.Size.Width}x{bounds.Size.Height} -> backing pixels {backing.Size.Width}x{backing.Size.Height}\nwindow visible: false (never ordered front)\n"));
                }
            }
            finally
            {
                ObjC.Send(window, "close");
            }
        });
    }
}
