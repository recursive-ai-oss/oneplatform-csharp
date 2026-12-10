using System.Linq;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;
using OnePlatform.Cocoa;

namespace OnePlatform.Shell;

/// <summary>
/// Login items on macOS. An app bundle registers itself with <c>SMAppService.mainAppService</c> (macOS 13 and later; the user can see and
/// switch it in System Settings, General, Login Items). A program outside a bundle has no such identity, so it gets a launch agent in
/// <c>~/Library/LaunchAgents</c> with <c>RunAtLoad</c>, which is how a command-line tool is started at login.
/// </summary>
internal static class MacLogin
{
    private const string ServiceManagement = "/System/Library/Frameworks/ServiceManagement.framework/ServiceManagement";

    public static void Enable(AutostartOptions o, string exe)
    {
        if (IsBundled())
        {
            Register(true);
            return;
        }

        LinuxDirs.WriteAtomic(AgentPath(o.AppId), LaunchAgentPlist(o.AppId, exe, o.Arguments));
    }

    public static void Disable(string appId)
    {
        if (IsBundled())
        {
            Register(false);
        }

        try
        {
            File.Delete(AgentPath(appId));
        }
        catch (IOException e)
        {
            throw new ShellUnavailableException("Autostart", "the launch agent could not be removed: " + e.Message, e);
        }
    }

    public static AutostartState Query(string appId)
    {
        if (File.Exists(AgentPath(appId)))
        {
            return AutostartState.Enabled;
        }

        if (!IsBundled())
        {
            return AutostartState.Disabled;
        }

        return Status() switch
        {
            1 => AutostartState.Enabled,
            2 => AutostartState.RequiresApproval,
            0 or 3 => AutostartState.Disabled,
            _ => AutostartState.Unknown,
        };
    }

    private static string AgentPath(string appId) =>
        System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "LaunchAgents", appId + ".plist");

    /// <summary>The property list of a launch agent that runs a program once at login.</summary>
    internal static string LaunchAgentPlist(string label, string exe, IEnumerable<string> arguments)
    {
        var sb = new StringBuilder("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<!DOCTYPE plist PUBLIC \"-//Apple//DTD PLIST 1.0//EN\" \"http://www.apple.com/DTDs/PropertyList-1.0.dtd\">\n<plist version=\"1.0\">\n<dict>\n");
        sb.Append("  <key>Label</key>\n  <string>").Append(SecurityElement.Escape(label)).Append("</string>\n  <key>ProgramArguments</key>\n  <array>\n");
        foreach (var a in new[] { exe }.Concat(arguments))
        {
            sb.Append("    <string>").Append(SecurityElement.Escape(a)).Append("</string>\n");
        }

        return sb.Append("  </array>\n  <key>RunAtLoad</key>\n  <true/>\n</dict>\n</plist>\n").ToString();
    }

    private static bool IsBundled()
    {
        if (!ObjC.IsSupported)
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

    private static nint Service()
    {
        _ = NativeLibrary.TryLoad(ServiceManagement, out _);
        var cls = ObjC.Class("SMAppService");
        if (cls == 0)
        {
            throw new ShellUnavailableException("Autostart", "SMAppService needs macOS 13 or later");
        }

        return Msg.Obj(cls, ObjC.Sel("mainAppService"));
    }

    // SMAppServiceStatus: 0 not registered, 1 enabled, 2 requires approval, 3 not found.
    private static long Status() => (long)Msg.Obj(Service(), ObjC.Sel("status"));

    private static unsafe void Register(bool on)
    {
        var svc = Service();
        nint error = 0;
        var ok = Msg.Flag(svc, ObjC.Sel(on ? "registerAndReturnError:" : "unregisterAndReturnError:"), (nint)(&error)) != 0;
        if (!ok && !(!on && Status() == 0))
        {
            var why = error == 0 ? "unknown error" : ObjC.ToManaged(Msg.Obj(error, ObjC.Sel("localizedDescription")));
            throw new ShellUnavailableException("Autostart", "macOS refused the login item: " + why);
        }
    }
}
