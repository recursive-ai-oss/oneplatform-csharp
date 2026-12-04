using System.Runtime.InteropServices;

namespace OnePlatform.SystemDesktop;

/// <summary>The Core Graphics and Accessibility entry points for system-wide input and display capture (Apple developer documentation names each). macOS only.</summary>
internal static unsafe partial class MacNative
{
    private const string CoreGraphics = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";
    private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private const string ApplicationServices = "/System/Library/Frameworks/ApplicationServices.framework/ApplicationServices";

    [LibraryImport(ApplicationServices, EntryPoint = "AXIsProcessTrusted")]
    [return: MarshalAs(UnmanagedType.U1)]
    public static partial bool AXIsProcessTrusted();

    [LibraryImport(CoreGraphics, EntryPoint = "CGPreflightScreenCaptureAccess")]
    [return: MarshalAs(UnmanagedType.U1)]
    public static partial bool CGPreflightScreenCaptureAccess();

    [LibraryImport(CoreGraphics, EntryPoint = "CGEventCreate")]
    public static partial nint CGEventCreate(nint source);

    [LibraryImport(CoreGraphics, EntryPoint = "CGEventGetLocation")]
    public static partial Cocoa.CGPoint CGEventGetLocation(nint ev);

    [LibraryImport(CoreGraphics, EntryPoint = "CGEventCreateMouseEvent")]
    public static partial nint CGEventCreateMouseEvent(nint source, uint type, Cocoa.CGPoint position, uint button);

    [LibraryImport(CoreGraphics, EntryPoint = "CGEventCreateKeyboardEvent")]
    public static partial nint CGEventCreateKeyboardEvent(nint source, ushort virtualKey, [MarshalAs(UnmanagedType.U1)] bool down);

    [LibraryImport(CoreGraphics, EntryPoint = "CGEventCreateScrollWheelEvent2")]
    public static partial nint CGEventCreateScrollWheelEvent2(nint source, uint units, uint wheelCount, int wheel1, int wheel2, int wheel3);

    [LibraryImport(CoreGraphics, EntryPoint = "CGEventKeyboardSetUnicodeString")]
    public static partial void CGEventKeyboardSetUnicodeString(nint ev, nuint length, char* text);

    [LibraryImport(CoreGraphics, EntryPoint = "CGEventSetFlags")]
    public static partial void CGEventSetFlags(nint ev, ulong flags);

    [LibraryImport(CoreGraphics, EntryPoint = "CGEventSetIntegerValueField")]
    public static partial void CGEventSetIntegerValueField(nint ev, uint field, long value);

    [LibraryImport(CoreGraphics, EntryPoint = "CGEventPost")]
    public static partial void CGEventPost(uint tap, nint ev);

    [LibraryImport(CoreFoundation, EntryPoint = "CFRelease")]
    public static partial void CFRelease(nint obj);

    [LibraryImport(CoreGraphics, EntryPoint = "CGGetActiveDisplayList")]
    public static partial int CGGetActiveDisplayList(uint max, uint* displays, uint* count);

    [LibraryImport(CoreGraphics, EntryPoint = "CGMainDisplayID")]
    public static partial uint CGMainDisplayID();

    [LibraryImport(CoreGraphics, EntryPoint = "CGDisplayBounds")]
    public static partial Cocoa.CGRect CGDisplayBounds(uint display);

    [LibraryImport(CoreGraphics, EntryPoint = "CGDisplayPixelsWide")]
    public static partial nuint CGDisplayPixelsWide(uint display);

    [LibraryImport(CoreGraphics, EntryPoint = "CGDisplayPixelsHigh")]
    public static partial nuint CGDisplayPixelsHigh(uint display);

    [LibraryImport(CoreGraphics, EntryPoint = "CGDisplayCreateImage")]
    public static partial nint CGDisplayCreateImage(uint display);

    [LibraryImport(CoreGraphics, EntryPoint = "CGImageGetWidth")]
    public static partial nuint CGImageGetWidth(nint image);

    [LibraryImport(CoreGraphics, EntryPoint = "CGImageGetHeight")]
    public static partial nuint CGImageGetHeight(nint image);

    [LibraryImport(CoreGraphics, EntryPoint = "CGImageRelease")]
    public static partial void CGImageRelease(nint image);

    [LibraryImport(CoreGraphics, EntryPoint = "CGColorSpaceCreateDeviceRGB")]
    public static partial nint CGColorSpaceCreateDeviceRGB();

    [LibraryImport(CoreGraphics, EntryPoint = "CGColorSpaceRelease")]
    public static partial void CGColorSpaceRelease(nint space);

    [LibraryImport(CoreGraphics, EntryPoint = "CGBitmapContextCreate")]
    public static partial nint CGBitmapContextCreate(byte* data, nuint width, nuint height, nuint bitsPerComponent, nuint bytesPerRow, nint space, uint bitmapInfo);

    [LibraryImport(CoreGraphics, EntryPoint = "CGContextDrawImage")]
    public static partial void CGContextDrawImage(nint context, Cocoa.CGRect rect, nint image);

    [LibraryImport(CoreGraphics, EntryPoint = "CGContextRelease")]
    public static partial void CGContextRelease(nint context);
}
