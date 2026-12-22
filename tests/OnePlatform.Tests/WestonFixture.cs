using System.Diagnostics;

namespace OnePlatform.Tests;

/// <summary>
/// A headless Weston compositor for Wayland tests. It uses the weston on PATH, or the tree named by ONEPLATFORM_TEST_WESTON (an extracted
/// package with usr/bin/weston). Tests skip themselves when neither exists.
/// </summary>
public sealed class WestonFixture : IDisposable
{
    private readonly Process? _process;
    private readonly string? _sessionDir;

    /// <summary>Stops (true) or resumes (false) the compositor process, to see how a client behaves when its window system stops answering.</summary>
    public void Freeze(bool frozen)
    {
        if (_process is null)
        {
            return;
        }

        using var kill = Process.Start(new ProcessStartInfo("/bin/kill", $"-{(frozen ? "STOP" : "CONT")} {_process.Id}") { UseShellExecute = false })!;
        kill.WaitForExit();
    }

    public WestonFixture()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var root = Environment.GetEnvironmentVariable("ONEPLATFORM_TEST_WESTON");
        if (string.IsNullOrEmpty(root) || !File.Exists(Path.Combine(root, "usr/bin/weston")))
        {
            root = null;
        }

        var exe = root is null ? OnPath("weston") : Path.Combine(root, "usr/bin/weston");
        if (exe is null)
        {
            return;
        }

        // A weston found on PATH inside an extracted package (<root>/usr/bin) needs the same redirection as a named tree.
        root ??= Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(exe)));
        var lib = Path.Combine(root ?? "/", "usr/lib/x86_64-linux-gnu");
        var start = new ProcessStartInfo { UseShellExecute = false };
        var modules = root is not (null or "/") && Directory.Exists(lib)
            ? Directory.EnumerateDirectories(lib, "libweston-*").FirstOrDefault(d => File.Exists(Path.Combine(d, "headless-backend.so")))
            : null;
        if (modules is not null)
        {
            start.Environment["LD_LIBRARY_PATH"] = lib + ":" + Path.Combine(lib, "weston");

            // The packaged binary looks for its modules in /usr/lib; point it at the extracted copies.
            start.Environment["WESTON_MODULE_MAP"] = string.Join(
                ';',
                $"headless-backend.so={modules}/headless-backend.so",
                $"desktop-shell.so={lib}/weston/desktop-shell.so",
                $"kiosk-shell.so={lib}/weston/kiosk-shell.so");
        }

        // The compositor has a home and XDG folders of its own, and no way to the user's session.
        var id = Guid.NewGuid().ToString("N")[..8];
        _sessionDir = Path.Combine(Path.GetTempPath(), "oneplatform-weston-" + Environment.ProcessId + "-" + id);
        var runtime = Path.Combine(_sessionDir, "run");
        Directory.CreateDirectory(runtime);
        File.SetUnixFileMode(runtime, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        start.Environment["XDG_RUNTIME_DIR"] = runtime;
        foreach (var (variable, folder) in new[] { ("HOME", "home"), ("XDG_DATA_HOME", "data"), ("XDG_CONFIG_HOME", "config"), ("XDG_CACHE_HOME", "cache"), ("XDG_STATE_HOME", "state") })
        {
            start.Environment[variable] = Directory.CreateDirectory(Path.Combine(_sessionDir, folder)).FullName;
        }

        foreach (var variable in new[] { "DBUS_SESSION_BUS_ADDRESS", "DISPLAY", "WAYLAND_DISPLAY" })
        {
            start.Environment.Remove(variable);
        }

        start.FileName = exe;
        var socket = "og-test-" + Environment.ProcessId + "-" + id;
        foreach (var a in new[] { "--backend=headless", "--renderer=pixman", "--socket=" + socket, "--width=1024", "--height=768", "--no-config", "--shell=" + (Environment.GetEnvironmentVariable("ONEPLATFORM_TEST_WESTON_SHELL") ?? "kiosk") })
        {
            start.ArgumentList.Add(a);
        }

        _process = Process.Start(start);
        var path = Path.Combine(runtime, socket);
        for (var i = 0; i < 100 && !File.Exists(path); i++)
        {
            Thread.Sleep(50);
        }

        if (File.Exists(path) && _process is { HasExited: false })
        {
            SocketPath = path;
        }
    }

    /// <summary>The absolute path of the compositor's socket, or null when no compositor could be started.</summary>
    public string? SocketPath { get; }

    public bool Available => SocketPath is not null;

    private static string? OnPath(string program) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(':', StringSplitOptions.RemoveEmptyEntries)
            .Select(directory => Path.GetFullPath(Path.Combine(directory, program)))
            .FirstOrDefault(File.Exists);

    public void Dispose()
    {
        if (_process is { HasExited: false })
        {
            _process.Kill();
            _process.WaitForExit(3000);
        }

        _process?.Dispose();
        if (_sessionDir is not null)
        {
            SessionFolder.Delete(_sessionDir);
        }
    }
}
