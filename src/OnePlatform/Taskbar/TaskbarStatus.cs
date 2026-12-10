namespace OnePlatform;

/// <summary>How a window's taskbar button, dock tile or launcher icon shows progress (<see cref="Window.SetTaskbarProgress"/>).</summary>
public enum TaskbarProgressState : byte
{
    /// <summary>No progress is shown.</summary>
    None,

    /// <summary>Work is going on and its length is unknown. Windows shows a marquee; where the system has no such display, a bar at 0.</summary>
    Indeterminate,

    /// <summary>A fraction of work is done.</summary>
    Normal,

    /// <summary>The work failed. Windows turns the bar red; elsewhere it looks like <see cref="Normal"/>.</summary>
    Error,

    /// <summary>The work is paused. Windows turns the bar yellow; elsewhere it looks like <see cref="Normal"/>.</summary>
    Paused,
}

/// <summary>The badge and progress an app asked for, as one value so every backend applies both from the same snapshot.</summary>
internal readonly record struct TaskbarStatus(int BadgeCount, TaskbarProgressState State, double Fraction)
{
    /// <summary>The fraction rounded onto 0..100 for the systems that take a percent.</summary>
    public int Percent => (int)Math.Round(Math.Clamp(Fraction, 0, 1) * 100);
}
