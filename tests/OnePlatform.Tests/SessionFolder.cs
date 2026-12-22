using System.Diagnostics;
using System.Text;

namespace OnePlatform.Tests;

/// <summary>
/// Removes the folder a test session lived in (its home and XDG folders, with the runtime directory in <c>run</c>), never through something
/// mounted inside it. A session's xdg-document-portal mounts a folder at <c>$XDG_RUNTIME_DIR/doc</c> through which files outside the session
/// can be reached, and gvfs mounts one at <c>$XDG_RUNTIME_DIR/gvfs</c>; a recursive delete goes through such a mount and removes the files
/// behind it. The shell counterpart is <c>tests/safe-session.sh</c>.
/// </summary>
internal static class SessionFolder
{
    /// <summary>
    /// On Linux: stops the processes whose home or XDG folders are inside <paramref name="folder"/>, unmounts its <c>run/doc</c> and
    /// <c>run/gvfs</c>, and deletes it. Elsewhere it only deletes. A folder that does not exist is left alone.
    /// </summary>
    /// <exception cref="InvalidOperationException">Something is still mounted inside, or the folder is a link; nothing was deleted.</exception>
    public static void Delete(string folder, string mountTable = "/proc/self/mountinfo")
    {
        if (!Directory.Exists(folder))
        {
            return;
        }

        if (!OperatingSystem.IsLinux())
        {
            Directory.Delete(folder, true);
            return;
        }

        var given = Path.GetFullPath(folder).TrimEnd('/');
        if (given.Length == 0 || new DirectoryInfo(given).LinkTarget is not null)
        {
            throw new InvalidOperationException($"Not deleting {folder}: it is the root or a symbolic link.");
        }

        var real = Resolve(given);
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (real == "/" || (home.Length > 0 && (Resolve(home) + "/").StartsWith(real + "/", StringComparison.Ordinal)))
        {
            throw new InvalidOperationException($"Not deleting {folder}: it is the root or holds the user's home directory.");
        }

        StopProcesses(given, real);

        var run = Resolve(real + "/run");
        foreach (var path in new[] { run + "/doc", run + "/gvfs" })
        {
            if (MountsAt(mountTable, path).Count > 0)
            {
                Run("fusermount3", "-u", path);
            }
        }

        var mounted = MountsAt(mountTable, real, run);
        if (mounted.Count > 0)
        {
            throw new InvalidOperationException($"Not deleting {folder}: still mounted: {string.Join(", ", mounted)}");
        }

        if (Run("rm", "-rf", "--one-file-system", "--", real) != 0)
        {
            throw new InvalidOperationException($"Could not delete {folder}.");
        }
    }

    // Mount points at or under any of the paths, compared in the form the table writes them (space, tab, newline and backslash in octal).
    private static List<string> MountsAt(string mountTable, params string[] paths)
    {
        var wanted = paths.Select(p => p.Replace("\\", "\\134").Replace(" ", "\\040").Replace("\t", "\\011").Replace("\n", "\\012")).ToArray();
        return File.ReadLines(mountTable)
            .Select(line => line.Split(' '))
            .Where(f => f.Length > 4 && wanted.Any(w => f[4] == w || f[4].StartsWith(w + "/", StringComparison.Ordinal)))
            .Select(f => f[4])
            .ToList();
    }

    private static void StopProcesses(string given, string real)
    {
        var deadline = Stopwatch.StartNew();
        var found = Processes(given, real);
        while (found.Count > 0)
        {
            foreach (var id in found)
            {
                try
                {
                    using var process = Process.GetProcessById(id);
                    process.Kill();
                    process.WaitForExit(2000);
                }
                catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    // It ended between the scan and here; the next scan says whether anything is left.
                }
            }

            found = Processes(given, real);
            if (found.Count > 0 && deadline.Elapsed > TimeSpan.FromSeconds(10))
            {
                throw new InvalidOperationException($"Not deleting {given}: processes of the session are still running: {string.Join(", ", found)}");
            }
        }
    }

    private static List<int> Processes(string given, string real)
    {
        var found = new List<int>();
        foreach (var directory in Directory.EnumerateDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(directory), out var id) || id == Environment.ProcessId)
            {
                continue;
            }

            string environment;
            try
            {
                environment = Encoding.UTF8.GetString(File.ReadAllBytes(directory + "/environ"));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            var inside = environment.Split('\0').Any(variable =>
                variable.Split('=', 2) is [var name, var value]
                && (name == "XDG_RUNTIME_DIR" || name.EndsWith("HOME", StringComparison.Ordinal))
                && new[] { given, real }.Any(f => value == f || value.StartsWith(f + "/", StringComparison.Ordinal)));
            if (inside)
            {
                found.Add(id);
            }
        }

        return found;
    }

    // The path with every symbolic link in it followed, whether or not its last part exists.
    private static string Resolve(string path)
    {
        var start = new ProcessStartInfo("readlink") { RedirectStandardOutput = true, UseShellExecute = false };
        start.ArgumentList.Add("-f");
        start.ArgumentList.Add("--");
        start.ArgumentList.Add(path);
        using var process = Process.Start(start)!;
        var resolved = process.StandardOutput.ReadToEnd().TrimEnd('\n');
        process.WaitForExit();
        return process.ExitCode == 0 && resolved.Length > 0 ? resolved : throw new InvalidOperationException($"Cannot resolve {path}.");
    }

    private static int Run(string program, params string[] arguments)
    {
        var start = new ProcessStartInfo(program) { UseShellExecute = false };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start)!;
        process.WaitForExit();
        return process.ExitCode;
    }
}
