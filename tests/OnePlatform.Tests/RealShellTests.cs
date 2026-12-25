using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security;
using Microsoft.Win32;
using OnePlatform.Shell;

namespace OnePlatform.Tests;

/// <summary>
/// The public registration calls against the real system: Windows' registry and its own association query, and launchd. They write to the
/// current user's settings, under names made up for each run and removed again, so they run only where <c>ONEPLATFORM_REAL_SHELL=1</c> says
/// the machine is there to be written to.
/// </summary>
public class RealShellTests
{
    private static bool Allowed => Environment.GetEnvironmentVariable("ONEPLATFORM_REAL_SHELL") == "1";

    private static string Unique() => Guid.NewGuid().ToString("N")[..8];

    [Fact]
    public void WindowsOpensARegisteredSchemeAndNothingIsLeftAfterwards()
    {
        Assert.SkipUnless(Allowed && OperatingSystem.IsWindows(), "writes to HKCU: Windows with ONEPLATFORM_REAL_SHELL=1");
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var id = Unique();
        var (scheme, appId) = ("optest" + id, "org.example.OnePlatformTest" + id);
        var key = @"Software\Classes\" + scheme;
        try
        {
            UrlSchemes.Register(new UrlSchemeRegistration { Scheme = scheme, AppId = appId, Name = "OnePlatform test" });

            Assert.True(UrlSchemes.IsRegistered(scheme, appId));
            Assert.Equal("\"" + Environment.ProcessPath + "\" \"%1\"", OpenCommand(scheme, protocol: true));

            UrlSchemes.Unregister(scheme, appId);

            Assert.False(UrlSchemes.IsRegistered(scheme, appId));
            Assert.False(Exists(key));
            Assert.Null(OpenCommand(scheme, protocol: true));
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(key, throwOnMissingSubKey: false);
        }
    }

    [Fact]
    public void WindowsOpensARegisteredFileTypeAndNothingIsLeftAfterwards()
    {
        Assert.SkipUnless(Allowed && OperatingSystem.IsWindows(), "writes to HKCU: Windows with ONEPLATFORM_REAL_SHELL=1");
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var id = Unique();
        var (extension, appId) = (".opt" + id, "org.example.OnePlatformTest" + id);
        var key = @"Software\Classes\" + extension;
        var progId = @"Software\Classes\" + appId + ".document";
        try
        {
            DocumentTypes.Register(new DocumentTypeRegistration
            {
                AppId = appId,
                Name = "OnePlatform test",
                Types = [new DocumentType { Extension = extension, MimeType = "application/x-oneplatform-test-" + id }],
            });

            Assert.True(DocumentTypes.IsRegistered(appId));
            Assert.Equal("\"" + Environment.ProcessPath + "\" \"%1\"", OpenCommand(extension, protocol: false));

            DocumentTypes.Unregister(appId);

            Assert.False(DocumentTypes.IsRegistered(appId));
            Assert.False(Exists(key));
            Assert.False(Exists(progId));
            // For an extension nobody has, Windows answers with its own "Open with" dialog rather than with nothing.
            Assert.DoesNotContain(Environment.ProcessPath!, OpenCommand(extension, protocol: false) ?? "", StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(key, throwOnMissingSubKey: false);
            Registry.CurrentUser.DeleteSubKeyTree(progId, throwOnMissingSubKey: false);
        }
    }

    [Fact]
    public void WindowsKeepsOpeningTheProgramThatAlreadyHeldAScheme()
    {
        Assert.SkipUnless(Allowed && OperatingSystem.IsWindows(), "writes to HKCU: Windows with ONEPLATFORM_REAL_SHELL=1");
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var id = Unique();
        var (scheme, appId) = ("optest" + id, "org.example.OnePlatformTest" + id);
        var key = @"Software\Classes\" + scheme;
        const string theirs = "\"C:\\oneplatform-test-other\\other.exe\" \"%1\"";
        try
        {
            using (var other = Registry.CurrentUser.CreateSubKey(key))
            {
                other.SetValue("", "URL:Other program");
                other.SetValue("URL Protocol", "");
                using var command = other.CreateSubKey(@"shell\open\command");
                command.SetValue("", theirs);
            }

            var before = Dump(key);

            UrlSchemes.Register(new UrlSchemeRegistration { Scheme = scheme, AppId = appId, Name = "OnePlatform test" });

            Assert.False(UrlSchemes.IsRegistered(scheme, appId));
            Assert.Equal(before, Dump(key));
            Assert.Equal(theirs, OpenCommand(scheme, protocol: true));

            UrlSchemes.Unregister(scheme, appId);

            Assert.Equal(before, Dump(key));
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(key, throwOnMissingSubKey: false);
        }
    }

    [Fact]
    public async Task LaunchdLoadsTheAgentAndKnowsItsProgram()
    {
        Assert.SkipUnless(Allowed && OperatingSystem.IsMacOS(), "writes to ~/Library/LaunchAgents: macOS with ONEPLATFORM_REAL_SHELL=1");
        var cancel = TestContext.Current.CancellationToken;
        var appId = "org.example.oneplatform-test." + Unique();
        var file = AgentFile(appId);
        var domain = Domain();
        // /usr/bin/true ignores them; they are there to come back from launchd as they went in.
        string[] arguments = ["two words", "a<b&c"];
        try
        {
            await Autostart.EnableAsync(new AutostartOptions { AppId = appId, Name = "OnePlatform test", Executable = "/usr/bin/true", Arguments = arguments }, cancel);

            Assert.Equal(AutostartState.Enabled, Autostart.Query(appId));
            var (lint, linted) = Run("/usr/bin/plutil", "-lint", file);
            Assert.True(lint == 0, linted);

            var (load, loaded) = Run("/bin/launchctl", "bootstrap", domain, file);
            Assert.True(load == 0, $"launchctl bootstrap {domain}: {load} {loaded}");
            var (print, known) = Run("/bin/launchctl", "print", domain + "/" + appId);
            Assert.True(print == 0, known);
            var lines = known.Split('\n').Select(l => l.Trim()).ToList();
            Assert.Contains("program = /usr/bin/true", lines);
            var at = lines.IndexOf("arguments = {");
            Assert.True(at >= 0, known);
            Assert.Equal(["/usr/bin/true", .. arguments, "}"], lines.Skip(at + 1).Take(arguments.Length + 2));

            var (unload, unloaded) = Run("/bin/launchctl", "bootout", domain + "/" + appId);
            Assert.True(unload == 0, unloaded);

            await Autostart.DisableAsync(appId, cancel);

            Assert.False(File.Exists(file));
            Assert.Equal(AutostartState.Disabled, Autostart.Query(appId));
            Assert.NotEqual(0, Run("/bin/launchctl", "print", domain + "/" + appId).Code);
        }
        finally
        {
            _ = Run("/bin/launchctl", "bootout", domain + "/" + appId);
            File.Delete(file);
        }
    }

    [Fact]
    public async Task AnAgentWrittenBy162IsReplacedAndRemoved()
    {
        Assert.SkipUnless(Allowed && OperatingSystem.IsMacOS(), "writes to ~/Library/LaunchAgents: macOS with ONEPLATFORM_REAL_SHELL=1");
        var cancel = TestContext.Current.CancellationToken;
        var appId = "org.example.oneplatform-test." + Unique();
        var file = AgentFile(appId);
        var options = new AutostartOptions { AppId = appId, Name = "OnePlatform test", Executable = "/usr/bin/true" };
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, AsWrittenBy162(appId, "/usr/bin/false"));
            Assert.Equal(AutostartState.Enabled, Autostart.Query(appId));

            await Autostart.EnableAsync(options, cancel);

            var text = File.ReadAllText(file);
            Assert.Contains("<string>/usr/bin/true</string>", text, StringComparison.Ordinal);
            Assert.Contains("X-OnePlatform-Generated", text, StringComparison.Ordinal);

            File.WriteAllText(file, AsWrittenBy162(appId, "/usr/bin/false"));
            await Autostart.DisableAsync(appId, cancel);
            Assert.False(File.Exists(file));
        }
        finally
        {
            File.Delete(file);
        }
    }

    // The bytes 1.6.2 wrote for a program without arguments, spelled out so that a later change of layout cannot change them here too.
    private static string AsWrittenBy162(string appId, string program) =>
        "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<!DOCTYPE plist PUBLIC \"-//Apple//DTD PLIST 1.0//EN\" \"http://www.apple.com/DTDs/PropertyList-1.0.dtd\">\n<plist version=\"1.0\">\n<dict>\n"
        + "  <key>Label</key>\n  <string>" + SecurityElement.Escape(appId) + "</string>\n  <key>ProgramArguments</key>\n  <array>\n"
        + "    <string>" + SecurityElement.Escape(program) + "</string>\n  </array>\n  <key>RunAtLoad</key>\n  <true/>\n</dict>\n</plist>\n";

    private static string AgentFile(string appId) =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "LaunchAgents", appId + ".plist");

    // The login session's domain where there is one, as at a real login; the user's otherwise.
    private static string Domain()
    {
        var uid = Run("/usr/bin/id", "-u").Output.Trim();
        return Run("/bin/launchctl", "print", "gui/" + uid).Code == 0 ? "gui/" + uid : "user/" + uid;
    }

    private static (int Code, string Output) Run(string program, params string[] arguments)
    {
        var info = new ProcessStartInfo(program, arguments) { RedirectStandardOutput = true, RedirectStandardError = true };
        using var process = Process.Start(info)!;
        var errors = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd();
        Assert.True(process.WaitForExit(30_000), program + " did not finish");
        return (process.ExitCode, output + errors.GetAwaiter().GetResult());
    }

    [SupportedOSPlatform("windows")]
    private static bool Exists(string key)
    {
        using var found = Registry.CurrentUser.OpenSubKey(key);
        return found is not null;
    }

    [SupportedOSPlatform("windows")]
    private static string Dump(string path)
    {
        using var key = Registry.CurrentUser.OpenSubKey(path);
        if (key is null)
        {
            return "";
        }

        var values = key.GetValueNames().Order(StringComparer.Ordinal).Select(n => path + "|" + n + "|" + key.GetValue(n));
        var below = key.GetSubKeyNames().Order(StringComparer.Ordinal).Select(n => Dump(path + @"\" + n));
        return string.Join('\n', values.Concat(below).Prepend(path));
    }

    // AssocQueryStringW with ASSOCSTR_COMMAND: what the shell would run for "open", or null when it knows no program.
    private static string? OpenCommand(string association, bool protocol)
    {
        var buffer = new char[2048];
        var length = (uint)buffer.Length;
        var result = AssocQueryString(protocol ? 0x1000 /* ASSOCF_IS_PROTOCOL */ : 0, 1, association, "open", buffer, ref length);
        return result == 0 ? new string(buffer, 0, (int)length).TrimEnd('\0') : null;
    }

    [DllImport("shlwapi.dll", EntryPoint = "AssocQueryStringW", CharSet = CharSet.Unicode)]
    private static extern int AssocQueryString(int flags, int what, string association, string verb, [Out] char[] output, ref uint length);
}
