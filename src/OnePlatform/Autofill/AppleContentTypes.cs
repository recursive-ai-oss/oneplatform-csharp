using System.Runtime.InteropServices;

namespace OnePlatform;

/// <summary>
/// Apple's text content types (<c>UITextContentType</c> on iOS, <c>NSTextContentType</c> on macOS) are <c>NSString</c> constants exported by
/// UIKit and AppKit. They are read from the framework by symbol name, so a constant the installed system version does not have is simply not
/// there: the hint is reported as unsupported rather than guessed from a string value the documentation does not promise.
/// </summary>
internal static unsafe class AppleContentTypes
{
    /// <summary>The <c>NSString *</c> constant for a hint, or 0 where the system has none.</summary>
    /// <param name="library">The framework's path.</param>
    /// <param name="prefix">The constant's name before the type name: <c>UITextContentType</c> or <c>NSTextContentType</c>.</param>
    /// <param name="hint">The hint.</param>
    internal static nint Lookup(string library, string prefix, AutofillHint hint)
    {
        var name = AutofillMaps.Apple(hint);
        if (name is null || !NativeLibrary.TryLoad(library, out var lib))
        {
            return 0;
        }

        return NativeLibrary.TryGetExport(lib, prefix + name, out var symbol) ? *(nint*)symbol : 0;
    }

    /// <summary>The hints the installed system has a constant for.</summary>
    internal static ulong Mask(string library, string prefix) => AutofillCapabilities.MaskOf(h => Lookup(library, prefix, h) != 0);
}
