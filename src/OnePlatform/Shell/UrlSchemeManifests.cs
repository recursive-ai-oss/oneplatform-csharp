using System.Security;

namespace OnePlatform.Shell;

/// <summary>
/// The package-side half of a URL scheme: the text an installer puts in a desktop entry, an MSIX manifest, an <c>Info.plist</c> or an
/// <c>AndroidManifest.xml</c> so the system routes <c>scheme:</c> links to the app (macOS, Android and iOS read nothing else), and the
/// MSIX start-up task. Each method returns a fragment to paste into the named place; the scheme is checked with
/// <see cref="UrlSchemes.IsValidScheme"/>.
/// </summary>
public static class UrlSchemeManifests
{
    /// <summary>Lines for the <c>[Desktop Entry]</c> group: the MIME type for the scheme. The <c>Exec</c> key must end in <c>%u</c> so the link is passed.</summary>
    /// <exception cref="ArgumentException">The scheme is not valid.</exception>
    public static string DesktopEntryMimeType(string scheme) => "MimeType=x-scheme-handler/" + Check(scheme).ToLowerInvariant() + ";";

    /// <summary>The <c>uap:Extension</c> element for <c>Package.appxmanifest</c>'s <c>Application/Extensions</c> (namespace <c>uap</c> declared as the Windows 10 UAP schema).</summary>
    /// <exception cref="ArgumentException">The scheme is not valid.</exception>
    public static string MsixProtocol(string scheme, string displayName) =>
        "<uap:Extension Category=\"windows.protocol\">\n  <uap:Protocol Name=\"" + Check(scheme).ToLowerInvariant() + "\">\n    <uap:DisplayName>" + SecurityElement.Escape(displayName) + "</uap:DisplayName>\n  </uap:Protocol>\n</uap:Extension>";

    /// <summary>The <c>desktop:Extension</c> element that starts an MSIX app at login (namespace <c>desktop</c> is the 2018 desktop schema, version 2 or 3 for <c>StartupTask</c>); the user can turn it off in Settings, Apps, Startup.</summary>
    /// <param name="taskId">The id the manifest gives the task.</param>
    /// <param name="displayName">The name Settings shows.</param>
    /// <param name="executable">The program inside the package.</param>
    public static string MsixStartupTask(string taskId, string displayName, string executable) =>
        "<desktop:Extension Category=\"windows.startupTask\" Executable=\"" + SecurityElement.Escape(executable) + "\" EntryPoint=\"Windows.FullTrustApplication\">\n  <desktop:StartupTask TaskId=\"" + SecurityElement.Escape(taskId) + "\" Enabled=\"false\" DisplayName=\"" + SecurityElement.Escape(displayName) + "\" />\n</desktop:Extension>";

    /// <summary>The <c>CFBundleURLTypes</c> entry for <c>Info.plist</c>, on macOS and iOS.</summary>
    /// <param name="scheme">The scheme.</param>
    /// <param name="bundleIdentifier">A name for this URL type, normally the bundle identifier.</param>
    /// <exception cref="ArgumentException">The scheme is not valid.</exception>
    public static string InfoPlistUrlTypes(string scheme, string bundleIdentifier) =>
        "<key>CFBundleURLTypes</key>\n<array>\n  <dict>\n    <key>CFBundleURLName</key>\n    <string>" + SecurityElement.Escape(bundleIdentifier) + "</string>\n    <key>CFBundleURLSchemes</key>\n    <array>\n      <string>" + Check(scheme).ToLowerInvariant() + "</string>\n    </array>\n  </dict>\n</array>";

    /// <summary>The <c>intent-filter</c> for the app's activity element in <c>AndroidManifest.xml</c>. Use <c>launchMode="singleTask"</c> on the activity so a link reaches the running copy (<c>onNewIntent</c>).</summary>
    /// <exception cref="ArgumentException">The scheme is not valid.</exception>
    public static string AndroidIntentFilter(string scheme) =>
        "<intent-filter>\n  <action android:name=\"android.intent.action.VIEW\" />\n  <category android:name=\"android.intent.category.DEFAULT\" />\n  <category android:name=\"android.intent.category.BROWSABLE\" />\n  <data android:scheme=\"" + Check(scheme).ToLowerInvariant() + "\" />\n</intent-filter>";

    private static string Check(string scheme)
    {
        ArgumentNullException.ThrowIfNull(scheme);
        return UrlSchemes.IsValidScheme(scheme) ? scheme : throw new ArgumentException("Not a usable URL scheme: letters, digits, '+', '-' and '.', starting with a letter, and not a web, file or mail scheme.", nameof(scheme));
    }
}
