using OnePlatform.Shell;

namespace OnePlatform;

public abstract partial class Window
{
    private TaskbarStatus _taskbar;

    /// <summary>The progress state last set with <see cref="SetTaskbarProgress"/>.</summary>
    public TaskbarProgressState TaskbarState => _taskbar.State;

    /// <summary>The progress fraction last set, 0 to 1.</summary>
    public double TaskbarFraction => _taskbar.Fraction;

    /// <summary>The badge last set with <see cref="SetBadgeCount"/>; 0 when there is none.</summary>
    public int BadgeCount => _taskbar.BadgeCount;

    /// <summary>The window's application id, which Linux launcher entries are keyed on. Set when the window is created.</summary>
    internal string AppId { get; set; } = "";

    /// <summary>
    /// Whether this window can show a badge and progress on the taskbar button, dock tile or launcher icon. True on Windows (taskbar
    /// button), macOS (dock tile), iOS (the badge only), and on Linux when the session bus is reachable; whether the desktop's shell draws
    /// what Linux sends depends on the shell (KDE Plasma's task manager does). False on Android and in the browser.
    /// </summary>
    public virtual bool CanShowTaskbarStatus => false;

    /// <summary>
    /// Shows progress on the window's taskbar button (Windows <c>ITaskbarList3</c>), the dock tile (macOS) or the launcher icon (Linux,
    /// the Unity LauncherEntry signal). Call from the UI thread. On macOS the dock tile belongs to the app, so the last window to set it wins.
    /// </summary>
    /// <param name="state">What to show; <see cref="TaskbarProgressState.None"/> clears it.</param>
    /// <param name="fraction">0 to 1, read for every state except <see cref="TaskbarProgressState.None"/> and <see cref="TaskbarProgressState.Indeterminate"/>.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="fraction"/> is outside 0..1 or not a number.</exception>
    /// <exception cref="ShellUnavailableException">This backend has no taskbar progress (see <see cref="CanShowTaskbarStatus"/>), or the service refused.</exception>
    public void SetTaskbarProgress(TaskbarProgressState state, double fraction = 0)
    {
        if (!Enum.IsDefined(state))
        {
            throw new ArgumentOutOfRangeException(nameof(state));
        }

        if (!(fraction >= 0 && fraction <= 1))
        {
            throw new ArgumentOutOfRangeException(nameof(fraction), "Progress is a fraction from 0 to 1.");
        }

        if (state is TaskbarProgressState.None or TaskbarProgressState.Indeterminate)
        {
            fraction = 0;
        }

        var next = _taskbar with { State = state, Fraction = fraction };
        ApplyTaskbarStatus(next);
        _taskbar = next;
    }

    /// <summary>
    /// Shows a count on the app's icon: the taskbar button's overlay icon (Windows, drawn as a red disc with the number, "9+" above 9), the
    /// dock tile's badge (macOS) or the app icon badge (iOS, which needs the user's notification permission), or the launcher count on
    /// Linux. Call from the UI thread.
    /// </summary>
    /// <param name="count">The number to show; 0 clears the badge.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="count"/> is negative.</exception>
    /// <exception cref="ShellUnavailableException">This backend has no badge (see <see cref="CanShowTaskbarStatus"/>), or the service refused.</exception>
    public void SetBadgeCount(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        var next = _taskbar with { BadgeCount = count };
        ApplyTaskbarStatus(next);
        _taskbar = next;
    }

    /// <summary>Applies both values on the system. The default is the typed "no such thing here" error; a backend that has one overrides it.</summary>
    private protected virtual void ApplyTaskbarStatus(TaskbarStatus status) =>
        throw new ShellUnavailableException("Taskbar status", $"the {App.Backend} backend has no taskbar button, dock tile or launcher icon to show it on");
}
