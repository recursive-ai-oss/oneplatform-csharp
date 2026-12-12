namespace OnePlatform;

/// <summary>What produced a pointer or touch event. The names follow the <c>pointerType</c> values of the W3C Pointer Events specification.</summary>
public enum PointerKind : byte
{
    /// <summary>A mouse, a trackpad or any other pointer that moves without touching the screen.</summary>
    Mouse,

    /// <summary>A finger on a touch screen.</summary>
    Touch,

    /// <summary>A pen or stylus.</summary>
    Pen,
}

/// <summary>The kind of text a field takes, which decides the soft keyboard's layout. Hardware keyboards ignore it.</summary>
public enum KeyboardType : byte
{
    /// <summary>Ordinary text.</summary>
    Text,

    /// <summary>An email address: the layout has <c>@</c> and <c>.</c> up front.</summary>
    Email,

    /// <summary>A number, with a decimal point where the system has one (the HTML <c>inputmode="decimal"</c> layout).</summary>
    Number,

    /// <summary>A telephone number.</summary>
    Phone,

    /// <summary>A web address.</summary>
    Url,

    /// <summary>A secret: the keyboard does not learn or suggest what is typed, and the system may hide the characters.</summary>
    Password,
}

/// <summary>The label of the keyboard's action key (the one that is Enter on a hardware keyboard). It arrives as <see cref="Key.Enter"/>.</summary>
public enum ReturnKey : byte
{
    /// <summary>The system's default label.</summary>
    Default,

    /// <summary>"Done": the field is finished.</summary>
    Done,

    /// <summary>"Go": open or submit.</summary>
    Go,

    /// <summary>"Next": move to the next field.</summary>
    Next,

    /// <summary>"Search".</summary>
    Search,

    /// <summary>"Send".</summary>
    Send,

    /// <summary>A line break, for a multi-line field.</summary>
    NewLine,
}

/// <summary>What a focused text field wants from the soft keyboard. Pass it to <see cref="Window.SetTextInput(bool, TextInputOptions, int, int, int, int)"/>.</summary>
public sealed record TextInputOptions
{
    /// <summary>The keyboard layout. The default is <see cref="KeyboardType.Text"/>.</summary>
    public KeyboardType Keyboard { get; init; } = KeyboardType.Text;

    /// <summary>The label of the action key. The default is <see cref="ReturnKey.Default"/>.</summary>
    public ReturnKey ReturnKey { get; init; } = ReturnKey.Default;

    /// <summary>Whether the keyboard may correct and complete words as the user types. Off by default: an app field wants what was typed.</summary>
    public bool Autocorrect { get; init; }

    /// <summary>
    /// What the field holds, so the system's password and contact suggestions appear over the keyboard (iOS: the text content type behind the
    /// AutoFill bar; macOS: the view's content type). <see cref="AutofillHint.None"/> by default. Android takes the hint from
    /// <see cref="Window.SetAutofillFields"/> instead.
    /// </summary>
    public AutofillHint Autofill { get; init; }
}

/// <summary>
/// Thrown when a phone or tablet capability the app asked for is missing: the system cannot do it, or the app is not set up for it. The
/// message names what was expected, so the fix is in the text.
/// </summary>
public class MobileCapabilityException : PlatformException
{
    /// <summary>Creates the exception.</summary>
    /// <param name="capability">What the app asked for, such as <c>soft keyboard types</c>.</param>
    /// <param name="expected">What has to be there, such as <c>the activity class dev.oneplatform.OnePlatformActivity</c>.</param>
    public MobileCapabilityException(string capability, string expected)
        : base($"{capability} is not available: expected {expected}.")
    {
        Capability = capability;
        Expected = expected;
    }

    /// <summary>What the app asked for.</summary>
    public string Capability { get; }

    /// <summary>What has to be there for it to work.</summary>
    public string Expected { get; }
}

/// <summary>Thrown by <see cref="Window.SetTextInput(bool, TextInputOptions, int, int, int, int)"/> when the keyboard cannot be shown as asked.</summary>
public sealed class TextInputUnavailableException : MobileCapabilityException
{
    /// <summary>Creates the exception.</summary>
    /// <param name="capability">What the app asked for.</param>
    /// <param name="expected">What has to be there.</param>
    public TextInputUnavailableException(string capability, string expected)
        : base(capability, expected)
    {
    }
}

/// <summary>Whether the system's own bars (status bar, navigation bar, home indicator) are shown over or beside the app.</summary>
public enum SystemBars : byte
{
    /// <summary>The bars are shown, as in an ordinary app. <see cref="Window.SafeArea"/> says how much of the window they cover.</summary>
    Visible,

    /// <summary>The bars are hidden (a full-screen app, a game or a video). On Android a swipe from the edge shows them for a moment; on iOS the home indicator fades and system gestures are deferred to a second swipe.</summary>
    Hidden,
}

/// <summary>The colour of the icons and text the system draws in its status and navigation bars, chosen to contrast with what the app draws behind them.</summary>
public enum SystemBarStyle : byte
{
    /// <summary>The system's own choice (usually from the light or dark theme).</summary>
    Auto,

    /// <summary>Light icons and text, for an app whose content behind the bars is dark.</summary>
    LightContent,

    /// <summary>Dark icons and text, for an app whose content behind the bars is light.</summary>
    DarkContent,
}

/// <summary>How a phone or tablet is held, in the terms of the screen's natural orientation.</summary>
public enum ScreenOrientation : byte
{
    /// <summary>The system has not said, or the window is on a desktop.</summary>
    Unknown,

    /// <summary>Upright: the short edge is the top.</summary>
    Portrait,

    /// <summary>Upside down.</summary>
    PortraitUpsideDown,

    /// <summary>On its side, with the top of the portrait screen towards the left.</summary>
    LandscapeLeft,

    /// <summary>On its side, with the top of the portrait screen towards the right.</summary>
    LandscapeRight,
}

/// <summary>Content to hand to the system's share UI with <see cref="PlatformApp.Share"/> or <see cref="PlatformApp.ShareAsync"/>.</summary>
/// <param name="Text">The text to share. May be empty when <see cref="Url"/> or <see cref="Files"/> carry the content (<see cref="PlatformApp.ShareAsync"/> only; <see cref="PlatformApp.Share"/> still needs text).</param>
/// <param name="Title">A title the share UI may show, or null.</param>
public readonly record struct ShareRequest(string Text, string? Title = null)
{
    /// <summary>An absolute web address to share with the text, or null. Only http, https and mailto-style absolute URIs are passed on.</summary>
    public string? Url { get; init; }

    /// <summary>Files to share, or null. Each is at most <see cref="ShareFile.MaxBytes"/> bytes.</summary>
    public IReadOnlyList<ShareFile>? Files { get; init; }
}

/// <summary>A file offered to the share UI: a name, a MIME type and either its bytes or the path of a file on disk.</summary>
public sealed class ShareFile
{
    /// <summary>The largest file a share carries, in bytes (64 MiB); a larger one is refused with <see cref="ArgumentException"/>.</summary>
    public const long MaxBytes = 64L << 20;

    private ShareFile(string name, string mimeType, ReadOnlyMemory<byte> data, string? path)
    {
        Name = name;
        MimeType = mimeType;
        Data = data;
        Path = path;
    }

    /// <summary>The file name the receiver sees, without a folder. Never empty.</summary>
    public string Name { get; }

    /// <summary>The MIME type, for example <c>image/png</c>. Never empty.</summary>
    public string MimeType { get; }

    /// <summary>The file's bytes, empty when <see cref="Path"/> is set.</summary>
    public ReadOnlyMemory<byte> Data { get; }

    /// <summary>The path of a file to read at share time, or null when <see cref="Data"/> holds the bytes.</summary>
    public string? Path { get; }

    /// <summary>A file held in memory.</summary>
    /// <param name="name">The name the receiver sees; folders in it are dropped.</param>
    /// <param name="mimeType">The MIME type, <c>type/subtype</c>.</param>
    /// <param name="data">The content, at most <see cref="MaxBytes"/> bytes.</param>
    /// <returns>The file.</returns>
    /// <exception cref="ArgumentException">The name or type is empty or malformed, or the content is too large.</exception>
    public static ShareFile FromBytes(string name, string mimeType, ReadOnlyMemory<byte> data)
    {
        if (data.Length > MaxBytes)
        {
            throw new ArgumentException("A shared file is at most 64 MiB.", nameof(data));
        }

        return new ShareFile(CleanName(name), CheckMime(mimeType), data, null);
    }

    /// <summary>A file on disk, read when the share starts.</summary>
    /// <param name="path">The file's path.</param>
    /// <param name="mimeType">The MIME type, <c>type/subtype</c>.</param>
    /// <param name="name">The name the receiver sees, or null for the path's file name.</param>
    /// <returns>The file.</returns>
    /// <exception cref="ArgumentException">The path or type is empty or malformed.</exception>
    public static ShareFile FromPath(string path, string mimeType, string? name = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        return new ShareFile(CleanName(name ?? System.IO.Path.GetFileName(path)), CheckMime(mimeType), default, path);
    }

    /// <summary>The bytes of the file, read from disk when it has a path. Throws <see cref="IOException"/> when the file is unreadable or over <see cref="MaxBytes"/>.</summary>
    internal byte[] ReadAll()
    {
        if (Path is null)
        {
            return Data.ToArray();
        }

        var info = new FileInfo(Path);
        if (!info.Exists || info.Length > MaxBytes)
        {
            throw new IOException("The file '" + Name + "' is missing or larger than 64 MiB.");
        }

        return File.ReadAllBytes(Path);
    }

    private static string CleanName(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var cut = name.Replace('\\', '/');
        cut = cut[(cut.LastIndexOf('/') + 1)..];
        var sb = new System.Text.StringBuilder(cut.Length);
        foreach (var c in cut)
        {
            sb.Append(char.IsControl(c) || c == ':' || c == '*' || c == '?' || c == '"' || c == '<' || c == '>' || c == '|' ? '_' : c);
        }

        var clean = sb.ToString().Trim();
        if (clean.Length == 0 || clean is "." or "..")
        {
            throw new ArgumentException("The file needs a name.", nameof(name));
        }

        return clean.Length > 120 ? clean[..120] : clean;
    }

    private static string CheckMime(string mime)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(mime);
        var m = mime.Trim();
        var slash = m.IndexOf('/', StringComparison.Ordinal);
        if (slash <= 0 || slash == m.Length - 1 || m.AsSpan().ContainsAnyInRange('\0', ' ') || m.Contains(';', StringComparison.Ordinal))
        {
            throw new ArgumentException("The MIME type must look like type/subtype.", nameof(mime));
        }

        return m;
    }
}

/// <summary>How a share ended.</summary>
public enum ShareStatus
{
    /// <summary>The user picked a target and the system took the content (the system cannot always tell more than that the target was started).</summary>
    Completed,

    /// <summary>The user closed the share UI without choosing a target.</summary>
    Cancelled,

    /// <summary>This system, window or request cannot be shared from; <see cref="ShareResult.Reason"/> says why.</summary>
    NotAvailable,
}

/// <summary>The answer of <see cref="PlatformApp.ShareAsync"/>.</summary>
/// <param name="Status">How the share ended.</param>
/// <param name="Reason">For <see cref="ShareStatus.NotAvailable"/>, a sentence saying what is missing; otherwise null.</param>
public readonly record struct ShareResult(ShareStatus Status, string? Reason = null)
{
    /// <summary>A result for a system that cannot share.</summary>
    /// <param name="reason">What is missing.</param>
    /// <returns>A <see cref="ShareStatus.NotAvailable"/> result.</returns>
    public static ShareResult Unavailable(string reason) => new(ShareStatus.NotAvailable, reason);
}

/// <summary>
/// Pure arithmetic on window insets, shared by the backends and by apps that lay out around the keyboard and the system bars.
/// All values are pixels measured inward from a window edge.
/// </summary>
public static class WindowInsets
{
    /// <summary>The distances content must keep clear of: the larger of the safe area and, at the bottom, the keyboard.</summary>
    /// <param name="safeArea">The window's safe area.</param>
    /// <param name="keyboardHeight">How far the keyboard covers the window from the bottom edge, 0 when it is hidden. A negative value counts as 0.</param>
    /// <returns>The combined insets.</returns>
    public static EdgeInsets Combine(EdgeInsets safeArea, int keyboardHeight) =>
        safeArea with { Bottom = Math.Max(safeArea.Bottom, Math.Max(0, keyboardHeight)) };

    /// <summary>The rectangle left after removing the insets from a window of the given size. It never has a negative size.</summary>
    /// <param name="width">Window width in pixels.</param>
    /// <param name="height">Window height in pixels.</param>
    /// <param name="insets">The insets to remove.</param>
    /// <returns>The remaining rectangle in window pixels.</returns>
    public static ScreenRect Remaining(int width, int height, EdgeInsets insets)
    {
        var left = Math.Clamp(insets.Left, 0, Math.Max(0, width));
        var top = Math.Clamp(insets.Top, 0, Math.Max(0, height));
        var right = Math.Clamp(insets.Right, 0, Math.Max(0, width) - left);
        var bottom = Math.Clamp(insets.Bottom, 0, Math.Max(0, height) - top);
        return new ScreenRect(left, top, Math.Max(0, width) - left - right, Math.Max(0, height) - top - bottom);
    }

    /// <summary>
    /// How far a focused field at <paramref name="fieldBottom"/> has to move up to stay above the keyboard, with a margin. 0 when it is already
    /// visible.
    /// </summary>
    /// <param name="fieldBottom">The field's bottom edge in window pixels.</param>
    /// <param name="windowHeight">Window height in pixels.</param>
    /// <param name="keyboardHeight">The keyboard's height in pixels.</param>
    /// <param name="margin">Space to leave between the field and the keyboard, in pixels.</param>
    /// <returns>The distance to scroll or move, in pixels, never negative.</returns>
    public static int ScrollToReveal(int fieldBottom, int windowHeight, int keyboardHeight, int margin = 0)
    {
        var top = windowHeight - Math.Max(0, keyboardHeight) - Math.Max(0, margin);
        return Math.Max(0, fieldBottom - top);
    }
}

/// <summary>
/// What a packager has to write into an Android manifest or an iOS Info.plist so the platform layer works: the settings the backends
/// were built and tested with. Values are the names the platforms document (Android's manifest reference, Apple's Information Property List keys).
/// </summary>
public static class MobileHosting
{
    /// <summary>The Android activity class that carries the input-method and window-inset hooks (see <see cref="AndroidActivityHost"/>). Add the package's prebuilt <c>build/android/OnePlatformActivity.dex</c> to the app as a dex file and name the class in the manifest.</summary>
    public const string AndroidActivityClass = "dev.oneplatform.OnePlatformActivity";

    /// <summary>The broadcast receiver class that takes push registrations and messages from Google Play services (see <see cref="OnePlatform.Shell.PushService"/>). It is in the same dex as <see cref="AndroidActivityClass"/>; declare it in the manifest with <c>android:permission="com.google.android.c2dm.permission.SEND"</c> and an intent filter for each of <c>com.google.android.c2dm.intent.RECEIVE</c> and <c>com.google.android.c2dm.intent.REGISTRATION</c> (category: the app's package name).</summary>
    public const string AndroidPushReceiverClass = "dev.oneplatform.OnePlatformPushReceiver";

    /// <summary>The manifest <c>android:configChanges</c> value the activity needs: the app is told of size, rotation, density and keyboard changes and keeps running, instead of being recreated.</summary>
    public const string AndroidConfigChanges = "orientation|screenSize|smallestScreenSize|screenLayout|density|keyboard|keyboardHidden|navigation|uiMode|fontScale|locale|layoutDirection|colorMode";

    /// <summary>The manifest <c>android:windowSoftInputMode</c> value: the window is not resized or panned for the keyboard, because the app reads <see cref="Window.KeyboardHeight"/> and lays itself out.</summary>
    public const string AndroidWindowSoftInputMode = "adjustNothing";

    /// <summary>The manifest <c>android:enableOnBackInvokedCallback</c> value: Back stays a key, so it arrives as <see cref="PlatformEventKind.BackRequested"/> and the app decides.</summary>
    public const string AndroidEnableOnBackInvokedCallback = "false";

    /// <summary>The native library name the activity loads (<c>android.app.lib_name</c> meta-data), as a hint: the packager uses its own library's name.</summary>
    public const string AndroidLibNameMetaData = "android.app.lib_name";

    /// <summary>The oldest Android API level the Android backend runs on.</summary>
    public const int AndroidMinSdk = 26;

    /// <summary>The Info.plist keys an iOS app needs, as key and value pairs of the plist's top-level dictionary, in the form of plist XML fragments.</summary>
    /// <returns>Name and XML value of each key.</returns>
    public static IReadOnlyList<(string Key, string XmlValue)> IosInfoPlistKeys() =>
    [
        ("UIApplicationSceneManifest",
            "<dict><key>UIApplicationSupportsMultipleScenes</key><false/><key>UISceneConfigurations</key><dict>" +
            "<key>UIWindowSceneSessionRoleApplication</key><array><dict><key>UISceneConfigurationName</key><string>Default</string>" +
            "<key>UISceneDelegateClassName</key><string>OnePlatformSceneDelegate</string></dict></array></dict></dict>"),
        ("UIRequiresFullScreen", "<true/>"),
        ("UIViewControllerBasedStatusBarAppearance", "<true/>"),
        ("UISupportedInterfaceOrientations", "<array><string>UIInterfaceOrientationPortrait</string><string>UIInterfaceOrientationLandscapeLeft</string><string>UIInterfaceOrientationLandscapeRight</string></array>"),
        ("UISupportedInterfaceOrientations~ipad", "<array><string>UIInterfaceOrientationPortrait</string><string>UIInterfaceOrientationPortraitUpsideDown</string><string>UIInterfaceOrientationLandscapeLeft</string><string>UIInterfaceOrientationLandscapeRight</string></array>"),
        ("UIApplicationSupportsIndirectInputEvents", "<true/>"),
        ("UILaunchScreen", "<dict/>"),
    ];

    /// <summary>The name of the Objective-C application delegate class the iOS host registers; pass it to <c>UIApplicationMain</c> through <see cref="IosAppHost.Run"/>.</summary>
    public const string IosApplicationDelegateClass = "OnePlatformAppDelegate";
}
