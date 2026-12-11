namespace OnePlatform.Cocoa;

/// <summary>
/// Whether the process runs from an application bundle. Some system services (the notification center, login items) raise an Objective-C
/// exception, which ends the process, when asked from a program that is not one. A program started through the <c>dotnet</c> host
/// has a bundle identifier of its own on some systems (the host carries an embedded property list), so the identifier alone does not tell:
/// the main bundle's path must be an <c>.app</c> folder as well.
/// </summary>
internal static class AppBundle
{
    /// <summary>True when the main bundle is an <c>.app</c> folder with a bundle identifier. Call after the Objective-C runtime is available.</summary>
    public static bool IsApp()
    {
        // Only pointer-returning messages are sent here, so every Apple system qualifies, not just the Cocoa backend's.
        if (!ObjC.IsRuntimeAvailable)
        {
            return false;
        }

        var bundle = Msg.Obj(ObjC.Class("NSBundle"), ObjC.Sel("mainBundle"));
        if (bundle == 0 || Msg.Obj(bundle, ObjC.Sel("bundleIdentifier")) == 0)
        {
            return false;
        }

        return ObjC.ToManaged(Msg.Obj(bundle, ObjC.Sel("bundlePath"))).EndsWith(".app", StringComparison.Ordinal);
    }
}
