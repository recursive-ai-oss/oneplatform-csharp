using System.Runtime.InteropServices;

namespace OnePlatform;

/// <summary>How options become UIKit's constants (UIKeyboardType, UIReturnKeyType, UIInterfaceOrientation). Free of Objective-C so they test anywhere.</summary>
internal static class IosInputMap
{
    /// <summary>UIKeyboardType: default 0, URL 3, phone pad 5, email address 7, decimal pad 8.</summary>
    public static nint KeyboardTypeFor(KeyboardType type) => type switch
    {
        KeyboardType.Email => 7,
        KeyboardType.Url => 3,
        KeyboardType.Number => 8,
        KeyboardType.Phone => 5,
        _ => 0,
    };

    /// <summary>UIReturnKeyType: default 0, go 1, next 4, search 6, send 7, done 9. A line break is the default key.</summary>
    public static nint ReturnKeyTypeFor(ReturnKey key) => key switch
    {
        ReturnKey.Go => 1,
        ReturnKey.Next => 4,
        ReturnKey.Search => 6,
        ReturnKey.Send => 7,
        ReturnKey.Done => 9,
        _ => 0,
    };
}

/// <summary>Orientation names. UIKit's landscape names are the side the home button (or indicator) is on, the opposite of the side the top of the screen points to.</summary>
internal static class IosOrientation
{
    /// <summary>From UIInterfaceOrientation: 1 portrait, 2 upside down, 3 landscape right (top of the screen to the left), 4 landscape left (top to the right).</summary>
    public static ScreenOrientation FromInterface(int value) => value switch
    {
        1 => ScreenOrientation.Portrait,
        2 => ScreenOrientation.PortraitUpsideDown,
        3 => ScreenOrientation.LandscapeLeft,
        4 => ScreenOrientation.LandscapeRight,
        _ => ScreenOrientation.Unknown,
    };
}

/// <summary>
/// How much of the app's view the soft keyboard covers. UIKit reports a keyboard's end frame in the screen's coordinate space; the
/// view's bounds are taken into that same space, intersected with the frame, and what remains at the bottom of the view is the cover
/// (UIKit's keyboard-notification guidance). Free of Objective-C so it tests anywhere.
/// </summary>
internal static class IosKeyboardCover
{
    /// <summary>
    /// The height in points the keyboard covers from the bottom of the view. <paramref name="keyboard"/> and <paramref name="view"/> are
    /// (x, y, width, height) in one coordinate space. An empty or non-overlapping frame covers nothing, and neither does a floating or
    /// undocked keyboard: it hovers above the bottom edge, so content is not pushed up for it.
    /// </summary>
    public static double Height((double X, double Y, double W, double H) keyboard, (double X, double Y, double W, double H) view)
    {
        if (!double.IsFinite(keyboard.X + keyboard.Y + keyboard.W + keyboard.H + view.X + view.Y + view.W + view.H) || keyboard.W <= 0 || keyboard.H <= 0 || view.W <= 0 || view.H <= 0)
        {
            return 0;
        }

        var left = Math.Max(keyboard.X, view.X);
        var right = Math.Min(keyboard.X + keyboard.W, view.X + view.W);
        var top = Math.Max(keyboard.Y, view.Y);
        var bottom = Math.Min(keyboard.Y + keyboard.H, view.Y + view.H);
        if (right <= left || bottom <= top)
        {
            return 0;
        }

        // One point of slack for the rounding between the two spaces.
        return bottom >= view.Y + view.H - 1 ? bottom - top : 0;
    }
}

/// <summary>The picture a CPU-presented window shows: a plain layer over the Metal one, holding one CGImage.</summary>
internal sealed class PixelLayerState
{
    public nint Layer;
}

/// <summary>Opening addresses, the share sheet and CPU pixels: the parts of the iOS backend that talk to UIKit and Core Graphics for the app thread.</summary>
internal static unsafe partial class IosShell
{
    private const string CoreGraphics = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";

    // kCGImageAlphaNoneSkipFirst (6) | kCGBitmapByteOrder32Little (2 << 12): blue, green, red, skipped byte, which is the BGRX the platform presents.
    private const uint BitmapInfoBgrx = 6 | (2 << 12);

    [LibraryImport(CoreGraphics)]
    private static partial nint CGColorSpaceCreateDeviceRGB();

    [LibraryImport(CoreGraphics)]
    private static partial void CGColorSpaceRelease(nint space);

    [LibraryImport(CoreGraphics)]
    private static partial nint CGBitmapContextCreate(void* data, nuint width, nuint height, nuint bitsPerComponent, nuint bytesPerRow, nint space, uint bitmapInfo);

    [LibraryImport(CoreGraphics)]
    private static partial nint CGBitmapContextCreateImage(nint context);

    [LibraryImport(CoreGraphics)]
    private static partial void CGContextRelease(nint context);

    [LibraryImport(CoreGraphics)]
    private static partial void CGImageRelease(nint image);

    /// <summary>Shows BGRX pixels over the whole view. The image is made here, on the calling thread, and handed to the layer on the main thread.</summary>
    internal static void PresentPixels(PixelLayerState state, ReadOnlySpan<byte> bgra, int width, int height)
    {
        var length = checked(width * height * 4);
        var copy = NativeMemory.Alloc((nuint)length);
        bgra[..length].CopyTo(new Span<byte>(copy, length));
        var space = CGColorSpaceCreateDeviceRGB();
        var context = CGBitmapContextCreate(copy, (nuint)width, (nuint)height, 8, (nuint)(width * 4), space, BitmapInfoBgrx);
        CGColorSpaceRelease(space);
        if (context == 0)
        {
            NativeMemory.Free(copy);
            throw new PlatformException("Core Graphics could not make a bitmap for the picture.");
        }

        var image = CGBitmapContextCreateImage(context);
        CGContextRelease(context);
        NativeMemory.Free(copy);
        if (image == 0)
        {
            throw new PlatformException("Core Graphics could not make an image of the picture.");
        }

        IosObjc.OnMain(() =>
        {
            try
            {
                var view = IosUi.View;
                if (view == 0)
                {
                    return;
                }

                var transaction = IosObjc.Cls("CATransaction");
                IosObjc.Void(transaction, IosObjc.Sel("begin"));
                IosObjc.Void(transaction, IosObjc.Sel("setDisableActions:"), (byte)1);
                if (state.Layer == 0)
                {
                    var layer = IosObjc.objc_retain(IosObjc.Obj(IosObjc.Alloc(IosObjc.Cls("CALayer")), IosObjc.Sel("init")));
                    IosObjc.Void(layer, IosObjc.Sel("setOpaque:"), (byte)1);
                    IosObjc.Void(layer, IosObjc.Sel("setContentsGravity:"), IosObjc.NSString("topLeft"));
                    IosObjc.Void(IosObjc.Obj(view, IosObjc.Sel("layer")), IosObjc.Sel("addSublayer:"), layer);
                    state.Layer = layer;
                }

                var bounds = IosObjc.Ret<CGRect>(view, IosObjc.Sel("bounds"));
                var scale = IosObjc.Dbl(view, IosObjc.Sel("contentScaleFactor"));
                IosObjc.Void(state.Layer, IosObjc.Sel("setFrame:"), bounds);
                IosObjc.Void(state.Layer, IosObjc.Sel("setContentsScale:"), scale);
                IosObjc.Void(state.Layer, IosObjc.Sel("setContents:"), image);
                IosObjc.Void(state.Layer, IosObjc.Sel("setHidden:"), (byte)0);
                IosObjc.Void(transaction, IosObjc.Sel("commit"));
            }
            finally
            {
                CGImageRelease(image);
            }
        });
    }

    /// <summary>Hands an address to the system (<c>UIApplication.open(_:options:completionHandler:)</c>). The system decides asynchronously whether anything handles it.</summary>
    internal static void OpenUrl(string url)
    {
        IosObjc.OnMain(() =>
        {
            var nsUrl = IosObjc.Obj(IosObjc.Cls("NSURL"), IosObjc.Sel("URLWithString:"), IosObjc.NSString(url));
            if (nsUrl == 0)
            {
                return;
            }

            var app = IosObjc.Obj(IosObjc.Cls("UIApplication"), IosObjc.Sel("sharedApplication"));
            var options = IosObjc.Obj(IosObjc.Cls("NSDictionary"), IosObjc.Sel("dictionary"));
            IosObjc.Void(app, IosObjc.Sel("openURL:options:completionHandler:"), nsUrl, options, (nint)0);
        });
    }

    /// <summary>Presents <c>UIActivityViewController</c> for the text, anchored to the middle of the view so it also works on an iPad, where the sheet is a popover.</summary>
    internal static void Share(string text)
    {
        IosObjc.OnMain(() =>
        {
            var view = IosUi.View;
            var root = IosUi.Window == 0 ? 0 : IosObjc.Obj(IosUi.Window, IosObjc.Sel("rootViewController"));
            if (view == 0 || root == 0)
            {
                return;
            }

            var items = IosObjc.Obj(IosObjc.Cls("NSArray"), IosObjc.Sel("arrayWithObject:"), IosObjc.NSString(text));
            var sheet = IosObjc.Autorelease(IosObjc.Obj(IosObjc.Alloc(IosObjc.Cls("UIActivityViewController")), IosObjc.Sel("initWithActivityItems:applicationActivities:"), items, (nint)0));
            var popover = IosObjc.Obj(sheet, IosObjc.Sel("popoverPresentationController"));
            if (popover != 0)
            {
                var bounds = IosObjc.Ret<CGRect>(view, IosObjc.Sel("bounds"));
                IosObjc.Void(popover, IosObjc.Sel("setSourceView:"), view);
                IosObjc.Void(popover, IosObjc.Sel("setSourceRect:"), new CGRect { Origin = new CGPoint { X = bounds.Size.Width / 2, Y = bounds.Size.Height / 2 }, Size = new CGSize { Width = 1, Height = 1 } });
            }

            IosObjc.Void(root, IosObjc.Sel("presentViewController:animated:completion:"), sheet, (byte)1, (nint)0);
        });
    }
}
