using System.Globalization;
using System.Text;
using OnePlatform.DBus;

namespace OnePlatform;

/// <summary>
/// Keep-above for a Wayland window under KWin. <c>xdg-toplevel</c> has no request for it, and KWin is the one compositor that offers a
/// documented way to do it from outside: its scripting interface on the session bus. The scope is deliberately narrow:
/// a script is loaded only for the moment of the change, it only sets or clears <c>keepAbove</c> on windows whose app id is this
/// app's own (on KWin 5 through <c>clientList()</c>, on KWin 6 through <c>windowList()</c>, whichever the running KWin has), and it is unloaded and its file removed before the call returns. Nothing is matched by title or size, and no other property is touched.
/// </summary>
internal static class KwinKeepAbove
{
    private const string Service = "org.kde.KWin";
    private const string ScriptingPath = "/Scripting";
    private const string ScriptingInterface = "org.kde.kwin.Scripting";
    private const string ScriptInterface = "org.kde.kwin.Script";
    private const string ReplyPath = "/org/oneplatform/KeepAbove";
    private const string ReplyInterface = "org.oneplatform.KeepAbove";
    private static readonly TimeSpan AnswerTimeout = TimeSpan.FromSeconds(3);
    private static int s_counter;

    /// <summary>True when KWin's scripting service is on the session bus. False when there is no session bus or another compositor runs.</summary>
    /// <param name="busAddress">A bus address to use instead of the session bus; for tests.</param>
    public static bool IsAvailable(string? busAddress = null)
    {
        try
        {
            using var bus = busAddress is null ? DBusConnection.ConnectSession() : DBusConnection.Connect(busAddress);
            return bus.NameHasOwner(Service);
        }
        catch (Exception e) when (e is PlatformException or DBusException or IOException or InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>
    /// The whole script. The app id and the wanted state are literals; the last line reports how many windows were changed to the
    /// caller's connection, which is how the caller knows the script has run before it unloads it.
    /// </summary>
    internal static string BuildScript(string appId, bool keepAbove, string replyName, string token) =>
        "// Sets or clears keepAbove on this application's own windows. It reads two properties to find them and writes one.\n"
        + "var appId = " + Literal(appId) + ";\n"
        + "var keep = " + (keepAbove ? "true" : "false") + ";\n"
        + "var changed = 0;\n"
        + "var windows = typeof workspace.windowList === \"function\" ? workspace.windowList() : workspace.clientList();\n"
        + "windows.forEach(function (w) {\n"
        + "    if (w.resourceClass === appId || w.desktopFileName === appId) {\n"
        + "        w.keepAbove = keep;\n"
        + "        changed++;\n"
        + "    }\n"
        + "});\n"
        + "callDBus(" + Literal(replyName) + ", " + Literal(ReplyPath) + ", " + Literal(ReplyInterface) + ", \"Done\", " + Literal(token) + " + \":\" + changed);\n";

    /// <summary>Sets or clears keepAbove on the windows KWin knows under <paramref name="appId"/>.</summary>
    /// <exception cref="KeepAboveUnavailableException">KWin is not there, refused the script, did not answer, or knows no such window.</exception>
    /// <param name="appId">The app id the windows were created with.</param>
    /// <param name="keepAbove">The wanted state.</param>
    /// <param name="busAddress">A bus address to use instead of the session bus; for tests.</param>
    public static void Apply(string appId, bool keepAbove, string? busAddress = null)
    {
        DBusConnection bus;
        try
        {
            bus = busAddress is null ? DBusConnection.ConnectSession() : DBusConnection.Connect(busAddress);
        }
        catch (Exception e) when (e is PlatformException or DBusException or IOException or InvalidOperationException)
        {
            throw new KeepAboveUnavailableException("There is no session bus to reach the compositor on: " + e.Message, "session bus");
        }

        using (bus)
        {
            if (!bus.NameHasOwner(Service))
            {
                throw new KeepAboveUnavailableException(
                    "This Wayland compositor has no way to keep a window above others (xdg-toplevel has no such request, and only KWin offers a scripting interface).", "KWin");
            }

            var runtime = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
            if (string.IsNullOrEmpty(runtime) || !Directory.Exists(runtime))
            {
                throw new KeepAboveUnavailableException("XDG_RUNTIME_DIR is not set, so there is nowhere private to put the script.", "XDG_RUNTIME_DIR");
            }

            var serial = Interlocked.Increment(ref s_counter).ToString(CultureInfo.InvariantCulture);
            var name = "oneplatform-keepabove-" + Environment.ProcessId.ToString(CultureInfo.InvariantCulture) + "-" + serial;
            var path = Path.Combine(runtime, name + ".js");
            var answer = new Answer(serial);
            bus.Export(ReplyPath, answer);
            try
            {
                File.WriteAllText(path, BuildScript(appId, keepAbove, bus.UniqueName, serial), new UTF8Encoding(false));
                if (!OperatingSystem.IsWindows())
                {
                    File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                }

                Run(bus, path, name, answer);
            }
            finally
            {
                bus.Unexport(ReplyPath);
                try
                {
                    File.Delete(path);
                }
                catch (IOException)
                {
                    // The file is private to the runtime directory; a failed delete costs nothing and the next boot clears it.
                }
            }

            if (answer.Changed == 0)
            {
                throw new KeepAboveUnavailableException(
                    "KWin knows no window with the app id '" + appId + "' yet; ask again once the window is shown.", "KWin window");
            }
        }
    }

    private static void Run(DBusConnection bus, string path, string name, Answer answer)
    {
        int id;
        try
        {
            id = bus.Call(Service, ScriptingPath, ScriptingInterface, "loadScript", DBusValue.FromString(path), DBusValue.FromString(name)).Body[0].GetInt32();
        }
        catch (DBusException e)
        {
            throw new KeepAboveUnavailableException("KWin would not load the script: " + e.Message, "KWin scripting");
        }

        try
        {
            if (id < 0)
            {
                throw new KeepAboveUnavailableException("KWin would not load the script (scripting may be disabled).", "KWin scripting");
            }

            RunLoaded(bus, id);
            if (!answer.Done.Wait(AnswerTimeout))
            {
                throw new KeepAboveUnavailableException("KWin did not run the script within " + AnswerTimeout.TotalSeconds + " s.", "KWin scripting");
            }
        }
        catch (DBusException e)
        {
            throw new KeepAboveUnavailableException("KWin would not run the script: " + e.Message, "KWin scripting");
        }
        finally
        {
            try
            {
                bus.Call(Service, ScriptingPath, ScriptingInterface, "unloadScript", DBusValue.FromString(name));
            }
            catch (DBusException)
            {
                // KWin already dropped it; the point is that nothing stays loaded.
            }
        }
    }

    /// <summary>
    /// Starts a loaded script. The object path of a loaded script differs by KWin generation: <c>/Scripting/Script&lt;id&gt;</c> on KWin 6,
    /// <c>/&lt;id&gt;</c> on KWin 5. Each is tried in turn; the one that exists answers, so no version string is read.
    /// </summary>
    private static void RunLoaded(DBusConnection bus, int id)
    {
        var n = id.ToString(CultureInfo.InvariantCulture);
        try
        {
            bus.Call(Service, ScriptingPath + "/Script" + n, ScriptInterface, "run");
        }
        catch (DBusException)
        {
            bus.Call(Service, "/" + n, ScriptInterface, "run");
        }
    }

    /// <summary>A string as a JavaScript literal: quotes, backslashes, control characters and the two line separators escaped.</summary>
    private static string Literal(string text)
    {
        var sb = new StringBuilder(text.Length + 2).Append('"');
        foreach (var c in text)
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case < ' ' or '\u2028' or '\u2029' or '<' or '>':
                    sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    break;
                default: sb.Append(c); break;
            }
        }

        return sb.Append('"').ToString();
    }

    /// <summary>Receives the script's report: <c>token:count</c>. Anything else is ignored.</summary>
    private sealed class Answer(string token) : DBusInterfaceHandler(ReplyInterface)
    {
        public ManualResetEventSlim Done { get; } = new(false);

        public int Changed { get; private set; }

        public override DBusValue[]? HandleMethodCall(DBusMessage message)
        {
            if (message.Member != "Done" || message.Body.Count != 1 || message.Body[0].Signature != "s")
            {
                return null;
            }

            var text = message.Body[0].GetString();
            var prefix = token + ":";
            if (text.StartsWith(prefix, StringComparison.Ordinal) && int.TryParse(text.AsSpan(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var n))
            {
                Changed = n;
                Done.Set();
            }

            return System.Array.Empty<DBusValue>();
        }
    }
}
