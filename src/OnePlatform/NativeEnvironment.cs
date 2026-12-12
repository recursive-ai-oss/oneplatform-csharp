namespace OnePlatform;

/// <summary>
/// Environment variables as the process's native libraries see them. <see cref="Environment.SetEnvironmentVariable(string, string?)"/> changes only
/// the runtime's own copy on Linux and macOS, so a native library that reads its settings with <c>getenv</c> (a graphics driver loader, say) never
/// sees it. This sets both.
/// </summary>
public static class NativeEnvironment
{
    /// <summary>Sets or removes a variable for managed code, for native code in this process and for child processes.</summary>
    /// <param name="name">The variable's name; not empty and without <c>=</c>.</param>
    /// <param name="value">The new value, or null to remove the variable.</param>
    /// <exception cref="ArgumentException"><paramref name="name"/> is empty or contains <c>=</c> or a NUL.</exception>
    /// <remarks>Call it before the native library reads the variable, on the thread that starts the app: the C library's environment is not safe to change while other threads read it.</remarks>
    public static void Set(string name, string? value)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        if (name.Contains('=') || name.Contains('\0'))
        {
            throw new ArgumentException("A variable name cannot contain '=' or NUL.", nameof(name));
        }

        lock (Gate)
        {
            Environment.SetEnvironmentVariable(name, value);
            if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            {
                _ = value is null ? Libc.Unsetenv(name) : Libc.Setenv(name, value, 1);
            }
        }
    }

    /// <summary>
    /// Held while the C library's environment changes. The C library's <c>setenv</c> may move the whole table, so a native library that reads the
    /// environment on another thread at that moment (the Vulkan loader reads <c>VK_*</c> variables while it starts) can read freed memory.
    /// Code in this family that calls such a library takes the same lock around the call.
    /// </summary>
    internal static readonly object Gate = new();
}
