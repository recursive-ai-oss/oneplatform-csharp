using System.Threading.Tasks;
using System.Runtime.InteropServices;

namespace OnePlatform.Shell;

/// <summary>A colour in sRGB with straight (not premultiplied) alpha, each channel 0 to 255.</summary>
/// <param name="R">Red.</param>
/// <param name="G">Green.</param>
/// <param name="B">Blue.</param>
/// <param name="A">Opacity: 255 is opaque.</param>
public readonly record struct ColorRgba(byte R, byte G, byte B, byte A = 255);

/// <summary>What <see cref="ColorChooser.PickAsync"/> starts from and how it reports.</summary>
public sealed class ColorChooserOptions
{
    /// <summary>The colour the dialog opens on. Defaults to white.</summary>
    public ColorRgba Initial { get; init; } = new(255, 255, 255);

    /// <summary>Whether the user may pick an opacity. Windows has no opacity control; there the result is always opaque.</summary>
    public bool AllowAlpha { get; init; }

    /// <summary>The dialog's title where the system lets a program set it (macOS). Windows' colour dialog has a fixed title.</summary>
    public string? Title { get; init; }

    /// <summary>
    /// The window that owns the dialog, as <c>win32:&lt;hex handle&gt;</c> (<see cref="Window.NativeHandle"/>) on Windows, or empty for none.
    /// Other systems ignore it.
    /// </summary>
    public string? ParentWindow
    {
        get => _parentWindow;
        init => _parentWindow = value;
    }

    private string? _parentWindow = "";

    /// <summary>
    /// The window that owns the dialog; its identifier is used when <see cref="ParentWindow"/> is empty. Set it and call
    /// <see cref="ColorChooser.PickAsync"/> from the thread that runs the window's events.
    /// </summary>
    public Window? Window { get; init; }

    internal void ResolveParent()
    {
        if (string.IsNullOrEmpty(_parentWindow) && Window is { } w)
        {
            _parentWindow = w.GetPortalParent();
        }
    }

    /// <summary>
    /// Called while the dialog is open each time the user changes the colour, where the system reports changes as they happen (macOS and
    /// iOS). It runs on the thread that runs the application's native event loop, so a program updates its own state there.
    /// </summary>
    public Action<ColorRgba>? Changed { get; init; }
}

/// <summary>The outcome of <see cref="ColorChooser.PickAsync"/>.</summary>
public sealed class ColorChooserResult
{
    internal ColorChooserResult(bool cancelled, ColorRgba color)
    {
        Cancelled = cancelled;
        Color = color;
    }

    /// <summary>True when the user closed the dialog without choosing; <see cref="Color"/> is then the colour it opened on.</summary>
    public bool Cancelled { get; }

    /// <summary>The colour the user chose.</summary>
    public ColorRgba Color { get; }
}

/// <summary>
/// The system's colour chooser: <c>ChooseColor</c> on Windows, <c>NSColorPanel</c> on macOS and <c>UIColorPickerViewController</c> on iOS 14 and
/// later. Android has none of its own, so a dialog of the package's activity shows a swatch and a slider per channel. Linux has none: the
/// desktop portals offer only a pick from the screen (<see cref="ScreenshotPortal"/>), which is a different thing, so a program falls back
/// to its own picker there.
/// </summary>
public static class ColorChooser
{
    /// <summary>Whether this system has a colour chooser to show. A false value means <see cref="PickAsync"/> throws <see cref="ShellUnavailableException"/> through its task.</summary>
    public static bool IsAvailable => OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() || OperatingSystem.IsIOS() || RunningOn.Android;

    /// <summary>
    /// Shows the chooser and completes when the user is done. On Windows it is modal to <see cref="ColorChooserOptions.ParentWindow"/>, runs on a
    /// thread of its own and completes on OK or Cancel. On macOS the shared colour panel is shown (it has no OK button): the task completes
    /// when the panel closes, with the last colour the user set, or cancelled when they never changed it. On iOS the sheet's Close completes it, as cancelled when the colour was never
    /// changed. On Android the dialog's OK completes it and Cancel or the back key cancels. Call it from the thread that runs the application
    /// on macOS, iOS and Android.
    /// </summary>
    /// <param name="options">Where to start and how to report.</param>
    /// <returns>The user's choice.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is null.</exception>
    /// <exception cref="ShellUnavailableException">Thrown through the task when the system has no colour chooser (Linux), the owner is not a Windows window, or a chooser is already open.</exception>
    public static Task<ColorChooserResult> PickAsync(ColorChooserOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.ResolveParent();
        try
        {
            if (OperatingSystem.IsWindows())
            {
                return WindowsColorDialog.Pick(options);
            }

            if (OperatingSystem.IsMacOS())
            {
                return MacColorPanel.Pick(options);
            }

            if (OperatingSystem.IsIOS())
            {
                return IosColorPicker.Pick(options);
            }

            if (RunningOn.Android)
            {
                return AndroidPickers.PickColor(options);
            }
        }
        catch (Exception e)
        {
            return Task.FromException<ColorChooserResult>(e);
        }

        return Task.FromException<ColorChooserResult>(new ShellUnavailableException(
            "Colour chooser",
            "a system that has one (Windows, macOS, iOS, Android); Linux offers none, so the application shows its own picker. To take a colour from the screen on Linux use ScreenshotPortal"));
    }
}

// ChooseColorW (Microsoft Learn, "ChooseColorW function" and "CHOOSECOLORW"): a modal dialog that blocks its thread, so it runs on its own.
internal static unsafe partial class WindowsColorDialog
{
    private const uint CcRgbInit = 0x1, CcFullOpen = 0x2, CcAnyColor = 0x100;

    [StructLayout(LayoutKind.Sequential)]
    private struct ChooseColorW
    {
        public uint StructSize;
        public nint Owner;
        public nint Instance;
        public uint RgbResult;
        public uint* CustomColors;
        public uint Flags;
        public nint CustomData;
        public nint Hook;
        public nint TemplateName;
    }

    [LibraryImport("comdlg32.dll", EntryPoint = "ChooseColorW")]
    private static partial int ChooseColor(ChooseColorW* data);

    // COLORREF is 0x00BBGGRR.
    internal static uint ToColorRef(ColorRgba c) => (uint)(c.R | (c.G << 8) | (c.B << 16));

    internal static ColorRgba FromColorRef(uint v) => new((byte)(v & 0xFF), (byte)((v >> 8) & 0xFF), (byte)((v >> 16) & 0xFF));

    public static Task<ColorChooserResult> Pick(ColorChooserOptions options)
    {
        var owner = WindowsFileDialogs.ParseOwner(options.ParentWindow);
        var done = new TaskCompletionSource<ColorChooserResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var custom = stackalloc uint[16];
                for (var i = 0; i < 16; i++)
                {
                    custom[i] = 0x00FFFFFF;
                }

                var data = new ChooseColorW
                {
                    StructSize = (uint)sizeof(ChooseColorW),
                    Owner = owner,
                    RgbResult = ToColorRef(options.Initial),
                    CustomColors = custom,
                    Flags = CcRgbInit | CcFullOpen | CcAnyColor,
                };
                var ok = ChooseColor(&data) != 0;
                done.TrySetResult(ok ? new ColorChooserResult(false, FromColorRef(data.RgbResult)) : new ColorChooserResult(true, options.Initial));
            }
            catch (Exception ex)
            {
                done.TrySetException(ex);
            }
        })
        {
            IsBackground = true,
            Name = "OnePlatform colour dialog",
        };
        thread.Start();
        return done.Task;
    }
}

// NSColorPanel (Apple's AppKit reference): one shared panel that reports changes as they happen and has no OK button, so the pick ends when
// the panel closes. Changes and the close arrive as notifications through blocks.
internal static unsafe class MacColorPanel
{
    private static bool s_open;

    public static Task<ColorChooserResult> Pick(ColorChooserOptions options)
    {
        using var pool = new Cocoa.Pool();
        if (s_open)
        {
            throw new ShellUnavailableException("Colour chooser", "no other colour chooser open (the system has one shared colour panel)");
        }

        var panel = Cocoa.Msg.Obj(Cocoa.ObjC.Class("NSColorPanel"), Cocoa.ObjC.Sel("sharedColorPanel"));
        if (panel == 0)
        {
            throw new ShellUnavailableException("Colour chooser", "the colour panel (AppKit did not provide it)");
        }

        Cocoa.Msg.Void(panel, Cocoa.ObjC.Sel("setShowsAlpha:"), (byte)(options.AllowAlpha ? 1 : 0));
        if (options.Title is { } title)
        {
            Cocoa.Msg.Void(panel, Cocoa.ObjC.Sel("setTitle:"), Cocoa.ObjC.NSString(title));
        }

        // Continuous: the panel reports every step of a drag, not only the end of one (NSColorPanel.isContinuous).
        Cocoa.Msg.Void(panel, Cocoa.ObjC.Sel("setContinuous:"), (byte)1);
        Cocoa.Msg.Void(panel, Cocoa.ObjC.Sel("setColor:"), MakeColor(options.Initial));

        var done = new TaskCompletionSource<ColorChooserResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var latest = options.Initial;
        var changed = false;
        var center = Cocoa.ObjC.Send(Cocoa.ObjC.Class("NSNotificationCenter"), "defaultCenter");
        nint changeToken = 0, closeToken = 0;
        var add = Cocoa.ObjC.Sel("addObserverForName:object:queue:usingBlock:");
        changeToken = Cocoa.ObjC.objc_retain(Cocoa.Msg.Obj(center, add, Cocoa.ObjC.NSString("NSColorPanelColorDidChangeNotification"), panel, (nint)0, MacDesktop.Block1(_ =>
        {
            latest = ReadColor(Cocoa.ObjC.Send(panel, "color"), options.AllowAlpha);
            changed = true;
            options.Changed?.Invoke(latest);
        })));
        closeToken = Cocoa.ObjC.objc_retain(Cocoa.Msg.Obj(center, add, Cocoa.ObjC.NSString("NSWindowWillCloseNotification"), panel, (nint)0, MacDesktop.Block1(_ =>
        {
            Cocoa.Msg.Void(center, Cocoa.ObjC.Sel("removeObserver:"), changeToken);
            Cocoa.Msg.Void(center, Cocoa.ObjC.Sel("removeObserver:"), closeToken);
            Cocoa.ObjC.objc_release(changeToken);
            Cocoa.ObjC.objc_release(closeToken);
            s_open = false;
            done.TrySetResult(new ColorChooserResult(!changed, latest));
        })));
        s_open = true;
        Cocoa.Msg.Void(panel, Cocoa.ObjC.Sel("makeKeyAndOrderFront:"), (nint)0);
        return done.Task;
    }

    private static nint MakeColor(ColorRgba c) =>
        Cocoa.Msg.Obj(Cocoa.ObjC.Class("NSColor"), Cocoa.ObjC.Sel("colorWithSRGBRed:green:blue:alpha:"), c.R / 255.0, c.G / 255.0, c.B / 255.0, c.A / 255.0);

    // Converts to sRGB first: the panel may hold a colour in another space (a picker's wheel, a catalogue colour), which has no red component.
    private static ColorRgba ReadColor(nint color, bool alpha)
    {
        var srgb = Cocoa.Msg.Obj(color, Cocoa.ObjC.Sel("colorUsingColorSpace:"), Cocoa.ObjC.Send(Cocoa.ObjC.Class("NSColorSpace"), "sRGBColorSpace"));
        if (srgb == 0)
        {
            return new ColorRgba(0, 0, 0);
        }

        double r = 0, g = 0, b = 0, a = 1;
        Cocoa.Msg.Void(srgb, Cocoa.ObjC.Sel("getRed:green:blue:alpha:"), (nint)(&r), (nint)(&g), (nint)(&b), (nint)(&a));
        return new ColorRgba(Channel(r), Channel(g), Channel(b), alpha ? Channel(a) : (byte)255);
    }

    private static byte Channel(double v) => (byte)Math.Clamp((int)Math.Round(v * 255), 0, 255);
}

// UIColorPickerViewController (Apple's UIKit reference, iOS 14): a sheet presented over the root view controller; its delegate hears each
// selection and the end. The delegate is one small class, defined once, that finds the pick it belongs to by a registry.
internal static unsafe class IosColorPicker
{
    private static nint s_delegateClass;
    private sealed class Pick1(TaskCompletionSource<ColorChooserResult> done, ColorChooserOptions options)
    {
        public readonly TaskCompletionSource<ColorChooserResult> Done = done;
        public readonly ColorChooserOptions Options = options;
        public ColorRgba Latest = options.Initial;
        public bool Changed;
    }

    private static readonly Dictionary<nint, Pick1> Picks = [];

    public static Task<ColorChooserResult> Pick(ColorChooserOptions options)
    {
        var done = new TaskCompletionSource<ColorChooserResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        string? failure = null;
        IosObjc.OnMainWait(() =>
        {
            var picker = IosObjc.Cls("UIColorPickerViewController");
            var root = IosPickers.Top();
            if (picker == 0 || root == 0)
            {
                failure = picker == 0 ? "iOS 14 or later" : "an application window to present from";
                return;
            }

            if (s_delegateClass == 0)
            {
                s_delegateClass = IosObjc.DefineClass("OnePlatformColorPickerDelegate", "NSObject", [],
                [
                    new("colorPickerViewController:didSelectColor:continuously:", (nint)(delegate* unmanaged<nint, nint, nint, nint, byte, void>)&DidSelect, "v@:@@B"),
                    new("colorPickerViewControllerDidFinish:", (nint)(delegate* unmanaged<nint, nint, nint, void>)&DidFinish, "v@:@"),
                ]);
            }

            var controller = IosObjc.Obj(IosObjc.Alloc(picker), IosObjc.Sel("init"));
            var handler = IosObjc.Obj(IosObjc.Alloc(s_delegateClass), IosObjc.Sel("init"));
            IosObjc.Void(controller, IosObjc.Sel("setDelegate:"), handler);
            IosObjc.Void(controller, IosObjc.Sel("setSupportsAlpha:"), (byte)(options.AllowAlpha ? 1 : 0));
            if (options.Title is { } title)
            {
                IosObjc.Void(controller, IosObjc.Sel("setTitle:"), IosObjc.NSString(title));
            }

            IosObjc.Void(controller, IosObjc.Sel("setSelectedColor:"), IosObjc.Obj(IosObjc.Cls("UIColor"), IosObjc.Sel("colorWithRed:green:blue:alpha:"), options.Initial.R / 255.0, options.Initial.G / 255.0, options.Initial.B / 255.0, options.Initial.A / 255.0));
            Picks[controller] = new Pick1(done, options);
            // A tablet presents it as a popover, which needs somewhere to point; the middle of the window is as good as any.
            var popover = IosObjc.Obj(controller, IosObjc.Sel("popoverPresentationController"));
            var view = IosUi.View;
            if (popover != 0 && view != 0)
            {
                var b = IosObjc.Ret<CGRect>(view, IosObjc.Sel("bounds"));
                IosObjc.Void(popover, IosObjc.Sel("setSourceView:"), view);
                IosObjc.Void(popover, IosObjc.Sel("setSourceRect:"), new CGRect { Origin = new CGPoint { X = b.Size.Width / 2, Y = b.Size.Height / 2 }, Size = new CGSize { Width = 1, Height = 1 } });
            }

            IosObjc.Void(root, IosObjc.Sel("presentViewController:animated:completion:"), controller, (byte)1, (nint)0);
        });
        if (failure is not null)
        {
            throw new ShellUnavailableException("Colour chooser", failure);
        }

        return done.Task;
    }

    private static ColorRgba Read(nint color, bool alpha)
    {
        double r = 0, g = 0, b = 0, a = 1;
        _ = IosObjc.Obj(color, IosObjc.Sel("getRed:green:blue:alpha:"), (nint)(&r), (nint)(&g), (nint)(&b), (nint)(&a));
        static byte Channel(double v) => (byte)Math.Clamp((int)Math.Round(v * 255), 0, 255);
        return new ColorRgba(Channel(r), Channel(g), Channel(b), alpha ? Channel(a) : (byte)255);
    }

    [UnmanagedCallersOnly]
    private static void DidSelect(nint self, nint cmd, nint controller, nint color, byte continuously)
    {
        if (Picks.TryGetValue(controller, out var pick))
        {
            pick.Latest = Read(color, pick.Options.AllowAlpha);
            pick.Changed = true;
            pick.Options.Changed?.Invoke(pick.Latest);
        }
    }

    [UnmanagedCallersOnly]
    private static void DidFinish(nint self, nint cmd, nint controller)
    {
        if (Picks.Remove(controller, out var pick))
        {
            // Closing is the only way out, so a colour that was never touched counts as backing out, as on macOS.
            pick.Done.TrySetResult(pick.Changed ? new ColorChooserResult(false, Read(IosObjc.Obj(controller, IosObjc.Sel("selectedColor")), pick.Options.AllowAlpha)) : new ColorChooserResult(true, pick.Options.Initial));
        }
    }
}
