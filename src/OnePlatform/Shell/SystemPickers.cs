using System.Globalization;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace OnePlatform.Shell;

/// <summary>What a date and time pick chooses.</summary>
public enum DateTimePickerKind
{
    /// <summary>A calendar day. The result's time of day is that of <see cref="DateTimePickerOptions.Initial"/>.</summary>
    Date,

    /// <summary>A time of day. The result's date is that of <see cref="DateTimePickerOptions.Initial"/>.</summary>
    Time,

    /// <summary>A day and a time, chosen one after the other on Android and together on iOS.</summary>
    DateTime,

    /// <summary>
    /// A month. Neither system has a month-only picker, so the day picker is shown and the result is the first day of the chosen day's month
    /// at 00:00.
    /// </summary>
    Month,

    /// <summary>
    /// An ISO 8601 week. Neither system has a week picker, so the day picker is shown and the result is the Monday of the chosen day's week
    /// at 00:00.
    /// </summary>
    Week,
}

/// <summary>
/// A place in the window that a popover points at on a tablet, in the window's pixels (the unit pointer positions are given in), top-left
/// origin. Phones show a sheet and ignore it.
/// </summary>
/// <param name="X">Left edge.</param>
/// <param name="Y">Top edge.</param>
/// <param name="Width">Width.</param>
/// <param name="Height">Height.</param>
public readonly record struct PickerAnchor(double X, double Y, double Width, double Height);

/// <summary>What <see cref="SystemPickers.PickDateTimeAsync"/> starts from and allows.</summary>
public sealed class DateTimePickerOptions
{
    /// <summary>What to choose. Defaults to <see cref="DateTimePickerKind.Date"/>.</summary>
    public DateTimePickerKind Kind { get; init; }

    /// <summary>The value the picker opens on, as a wall-clock time: its <see cref="DateTime.Kind"/> and any zone are ignored and the answer has <see cref="DateTimeKind.Unspecified"/>. Defaults to the start of today.</summary>
    public DateTime Initial { get; init; } = DateTime.Today;

    /// <summary>The earliest value the picker allows, or null for none. The system pickers apply it to the day; a time of day is only enforced by clamping the answer, so for <see cref="DateTimePickerKind.Time"/> give the limits on the <see cref="Initial"/> date.</summary>
    public DateTime? Min { get; init; }

    /// <summary>The latest value the picker allows, or null for none.</summary>
    public DateTime? Max { get; init; }

    /// <summary>
    /// The granularity of the time of day in seconds: 60 (the default) offers every minute, 900 every quarter hour. The pickers offer whole
    /// minutes at best (iOS takes divisors of an hour up to 30 minutes), so a finer step is treated as 60 and a coarser one that the picker
    /// cannot show is applied by rounding the answer to the nearest step. A value below 1 is an error.
    /// </summary>
    public int StepSeconds { get; init; } = 60;

    /// <summary>Where a tablet's popover points; null centres it. Ignored on Android and on phones.</summary>
    public PickerAnchor? Anchor { get; init; }

    /// <summary>A title for the sheet where the system shows one (iOS); null for none.</summary>
    public string? Title { get; init; }
}

/// <summary>One choice in <see cref="OptionPickerOptions.Items"/>.</summary>
/// <param name="Label">The text shown.</param>
/// <param name="Disabled">True for a choice that is listed but cannot be chosen.</param>
/// <param name="Group">The heading it sits under, or null for none. Neighbouring items with the same group form one section.</param>
public readonly record struct PickerOption(string Label, bool Disabled = false, string? Group = null);

/// <summary>What <see cref="SystemPickers.PickOptionsAsync"/> offers.</summary>
public sealed class OptionPickerOptions
{
    /// <summary>The choices, in order. At most <see cref="SystemPickers.MaxOptions"/>.</summary>
    public required IReadOnlyList<PickerOption> Items { get; init; }

    /// <summary>The indexes into <see cref="Items"/> that start chosen. At most one unless <see cref="Multiple"/> is set; none (the default) for no choice.</summary>
    public IReadOnlyList<int> Selected { get; init; } = [];

    /// <summary>True to let the user choose any number of items and confirm with OK or Done; false to finish on the first tap.</summary>
    public bool Multiple { get; init; }

    /// <summary>Where a tablet's popover points; null centres it. Ignored on Android and on phones.</summary>
    public PickerAnchor? Anchor { get; init; }

    /// <summary>A title for the sheet or dialog; null for none.</summary>
    public string? Title { get; init; }
}

/// <summary>
/// The pickers a phone gives for form fields: a date and time sheet, a list of choices and (through <see cref="ColorChooser"/>) a colour
/// chooser. They are the system's own: <c>UIDatePicker</c> and a table in a sheet on iOS, <c>DatePickerDialog</c>, <c>TimePickerDialog</c> and
/// <c>AlertDialog</c> on Android. Call from the app thread. Every pick completes with null when the user backs out.
/// </summary>
/// <remarks>
/// <para>Desktops: Windows, Linux and macOS have no system date or option sheet that suits a window, so the calls throw
/// <see cref="ShellUnavailableException"/> through the task and <see cref="IsAvailable"/> is false; the application's own popup stays. On macOS
/// the colour chooser exists (<see cref="ColorChooser"/>); the others do not.</para>
/// <para>One pick at a time: a second call while one is open throws <see cref="InvalidOperationException"/> through its task.</para>
/// </remarks>
public static class SystemPickers
{
    /// <summary>The most items an option pick takes; a longer list should be a searchable page of the app's own.</summary>
    public const int MaxOptions = 5000;

    /// <summary>True on Android and iOS, where the system pickers exist.</summary>
    public static bool IsAvailable => RunningOn.Phone;

    /// <summary>Shows the system date and time picker.</summary>
    /// <param name="options">What to choose and the limits.</param>
    /// <param name="cancellation">Cancels the wait; the system sheet stays until the user closes it and its answer is dropped.</param>
    /// <returns>The chosen value with <see cref="DateTimeKind.Unspecified"/>, shaped by <see cref="DateTimePickerOptions.Kind"/> and clamped to the limits; null when the user backed out.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is null.</exception>
    /// <exception cref="ArgumentException">A limit or the step is out of range (thrown through the task).</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    /// <exception cref="ShellUnavailableException">This system has no such picker (desktops), or the app has no window to show it over (through the task).</exception>
    /// <exception cref="MobileCapabilityException">The Android activity lacks the picker hooks: use the <c>OnePlatformActivity.dex</c> of this version (through the task).</exception>
    public static async Task<DateTime?> PickDateTimeAsync(DateTimePickerOptions options, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        cancellation.ThrowIfCancellationRequested();
        PickerMath.Validate(options);
        var raw = await PickerBackends.PickDate(options, cancellation).ConfigureAwait(false);
        return raw is null ? null : PickerMath.Finish(options, raw.Value);
    }

    /// <summary>Shows a list of choices in the system's way: a bottom sheet list on iOS, a single or multiple choice dialog on Android.</summary>
    /// <param name="options">The choices, what starts chosen and whether more than one may be.</param>
    /// <param name="cancellation">Cancels the wait; the system sheet stays until the user closes it and its answer is dropped.</param>
    /// <returns>The chosen indexes into <see cref="OptionPickerOptions.Items"/>, ascending (one for a single pick; any number, even none, for a multiple pick); null when the user backed out. Disabled items are never in it.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is null.</exception>
    /// <exception cref="ArgumentException">There are too many items, a selected index is out of range, or several are selected without <see cref="OptionPickerOptions.Multiple"/> (through the task).</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    /// <exception cref="ShellUnavailableException">This system has no such picker (desktops), or the app has no window to show it over (through the task).</exception>
    /// <exception cref="MobileCapabilityException">The Android activity lacks the picker hooks (through the task).</exception>
    public static async Task<IReadOnlyList<int>?> PickOptionsAsync(OptionPickerOptions options, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        cancellation.ThrowIfCancellationRequested();
        PickerMath.Validate(options);
        var raw = await PickerBackends.PickOptions(options, cancellation).ConfigureAwait(false);
        return raw is null ? null : PickerMath.CheckAnswer(options, raw);
    }

    /// <summary>Shows a list of plain labels and returns the one chosen.</summary>
    /// <param name="labels">The choices.</param>
    /// <param name="selected">The index that starts chosen, or -1 for none.</param>
    /// <param name="anchor">Where a tablet's popover points.</param>
    /// <param name="title">A title, or null.</param>
    /// <param name="cancellation">Cancels the wait.</param>
    /// <returns>The chosen index, or null when the user backed out.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="labels"/> is null.</exception>
    /// <exception cref="ShellUnavailableException">See <see cref="PickOptionsAsync"/>.</exception>
    public static async Task<int?> PickOptionAsync(IReadOnlyList<string> labels, int selected = -1, PickerAnchor? anchor = null, string? title = null, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(labels);
        var items = new PickerOption[labels.Count];
        for (var i = 0; i < items.Length; i++)
        {
            items[i] = new PickerOption(labels[i]);
        }

        var result = await PickOptionsAsync(new OptionPickerOptions { Items = items, Selected = selected < 0 ? [] : [selected], Anchor = anchor, Title = title }, cancellation).ConfigureAwait(false);
        return result is { Count: > 0 } ? result[0] : null;
    }
}

/// <summary>Picks the platform half of a pick.</summary>
internal static class PickerBackends
{
    public static Task<DateTime?> PickDate(DateTimePickerOptions options, CancellationToken cancellation)
    {
        if (OperatingSystem.IsIOS())
        {
            return IosPickers.PickDate(options, cancellation);
        }

        if (RunningOn.Android)
        {
            return AndroidPickers.PickDate(options, cancellation);
        }

        throw Unavailable("Date and time picker");
    }

    public static Task<IReadOnlyList<int>?> PickOptions(OptionPickerOptions options, CancellationToken cancellation)
    {
        if (OperatingSystem.IsIOS())
        {
            return IosPickers.PickOptions(options, cancellation);
        }

        if (RunningOn.Android)
        {
            return AndroidPickers.PickOptions(options, cancellation);
        }

        throw Unavailable("Option picker");
    }

    public static ShellUnavailableException Unavailable(string what) =>
        new(what, "a phone (Android or iOS); desktops have no system sheet for it, so the application shows its own popup");
}

/// <summary>The pure parts of the pickers: checking what the app asked for, shaping what the system answered, and the text the Android activity takes.</summary>
internal static class PickerMath
{
    public const string Stamp = "yyyy-MM-dd HH:mm:ss";

    public static void Validate(DateTimePickerOptions o)
    {
        if (o.StepSeconds < 1)
        {
            throw new ArgumentException("The step must be at least 1 second.", nameof(o));
        }

        if (o.Min is { } min && o.Max is { } max && min > max)
        {
            throw new ArgumentException("Min is after Max.", nameof(o));
        }

        if (!Enum.IsDefined(o.Kind))
        {
            throw new ArgumentException("Unknown picker kind.", nameof(o));
        }
    }

    public static void Validate(OptionPickerOptions o)
    {
        ArgumentNullException.ThrowIfNull(o.Items);
        if (o.Items.Count > SystemPickers.MaxOptions)
        {
            throw new ArgumentException($"At most {SystemPickers.MaxOptions} items.", nameof(o));
        }

        var seen = new HashSet<int>();
        foreach (var i in o.Selected)
        {
            if ((uint)i >= (uint)o.Items.Count)
            {
                throw new ArgumentException($"Selected index {i} is outside the {o.Items.Count} items.", nameof(o));
            }

            seen.Add(i);
        }

        if (!o.Multiple && seen.Count > 1)
        {
            throw new ArgumentException("Several items are selected but Multiple is not set.", nameof(o));
        }

        foreach (var item in o.Items)
        {
            ArgumentNullException.ThrowIfNull(item.Label);
        }
    }

    /// <summary>Shapes a wall-clock answer: the kind's truncation, the step, then the limits.</summary>
    public static DateTime Finish(DateTimePickerOptions o, DateTime raw)
    {
        var v = DateTime.SpecifyKind(raw, DateTimeKind.Unspecified);
        switch (o.Kind)
        {
            case DateTimePickerKind.Date:
                v = v.Date + TimeOnlyOf(o.Initial);
                break;
            case DateTimePickerKind.Time:
                v = o.Initial.Date + RoundStep(v.TimeOfDay, o.StepSeconds);
                break;
            case DateTimePickerKind.DateTime:
                v = v.Date + RoundStep(v.TimeOfDay, o.StepSeconds);
                break;
            case DateTimePickerKind.Month:
                v = new DateTime(v.Year, v.Month, 1);
                break;
            case DateTimePickerKind.Week:
                v = v.Date.AddDays(-(((int)v.DayOfWeek + 6) % 7));
                break;
        }

        if (o.Min is { } min && v < min)
        {
            v = min;
        }

        if (o.Max is { } max && v > max)
        {
            v = max;
        }

        return DateTime.SpecifyKind(v, DateTimeKind.Unspecified);
    }

    private static TimeSpan TimeOnlyOf(DateTime d) => d.TimeOfDay;

    /// <summary>The nearest multiple of <paramref name="stepSeconds"/> in the day (the end of the day stays inside it).</summary>
    public static TimeSpan RoundStep(TimeSpan t, int stepSeconds)
    {
        var seconds = Math.Floor(t.TotalSeconds);
        var rounded = Math.Round(seconds / stepSeconds) * stepSeconds;
        return TimeSpan.FromSeconds(Math.Min(rounded, 24 * 3600 - 1));
    }

    /// <summary>The picker's own minute granularity for a step: the largest divisor of an hour, up to 30 minutes, that is not above the step.</summary>
    public static int MinuteInterval(int stepSeconds)
    {
        int[] allowed = [1, 2, 3, 4, 5, 6, 10, 12, 15, 20, 30];
        var minutes = stepSeconds / 60;
        var best = 1;
        foreach (var a in allowed)
        {
            if (a <= minutes)
            {
                best = a;
            }
        }

        return best;
    }

    /// <summary>The answer of an option pick as the app may use it: sorted, unique, in range, none of them disabled.</summary>
    /// <exception cref="ShellUnavailableException">The system's answer cannot be what was offered.</exception>
    public static IReadOnlyList<int> CheckAnswer(OptionPickerOptions o, IReadOnlyList<int> answer)
    {
        var set = new SortedSet<int>();
        foreach (var i in answer)
        {
            if ((uint)i >= (uint)o.Items.Count || o.Items[i].Disabled)
            {
                throw new ShellUnavailableException("Option picker", $"an answer that is one of the enabled items (the system returned {i} of {o.Items.Count})");
            }

            set.Add(i);
        }

        if (!o.Multiple && set.Count > 1)
        {
            throw new ShellUnavailableException("Option picker", "a single answer");
        }

        return [.. set];
    }

    public static string Format(DateTime d) => d.ToString(Stamp, CultureInfo.InvariantCulture);

    public static string Format(DateTime? d) => d is { } v ? Format(v) : "";

    public static bool TryParse(string text, out DateTime value) =>
        DateTime.TryParseExact(text, Stamp, CultureInfo.InvariantCulture, DateTimeStyles.None, out value);

    private const char Field = '\u001f';
    private const char Record = '\u001e';

    /// <summary>The items for the activity: records of <c>label US group US disabled US selected</c>, joined by U+001E. Separators inside text become spaces.</summary>
    public static string EncodeItems(OptionPickerOptions o)
    {
        var selected = new HashSet<int>(o.Selected);
        var sb = new StringBuilder();
        for (var i = 0; i < o.Items.Count; i++)
        {
            if (i > 0)
            {
                sb.Append(Record);
            }

            var item = o.Items[i];
            sb.Append(Clean(item.Label)).Append(Field).Append(Clean(item.Group ?? "")).Append(Field).Append(item.Disabled ? '1' : '0').Append(Field).Append(selected.Contains(i) ? '1' : '0');
        }

        return sb.ToString();
    }

    private static string Clean(string s) => s.Replace(Record, ' ').Replace(Field, ' ');

    /// <summary>Reads the activity's option answer: <c>ok:</c> and comma-separated indexes. Null when the text is not that.</summary>
    public static IReadOnlyList<int>? ParseIndexes(string reply)
    {
        if (!reply.StartsWith("ok:", StringComparison.Ordinal) || reply.Length > 100_000)
        {
            return null;
        }

        var list = new List<int>();
        foreach (var part in reply.AsSpan(3).ToString().Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var i))
            {
                return null;
            }

            list.Add(i);
        }

        return list;
    }

    /// <summary>
    /// The sections of a list: runs of neighbouring items with the same group, each with its heading (null for none) and the item indexes.
    /// </summary>
    public static List<(string? Title, List<int> Items)> Sections(IReadOnlyList<PickerOption> items)
    {
        var sections = new List<(string? Title, List<int> Items)>();
        string? current = null;
        for (var i = 0; i < items.Count; i++)
        {
            var group = items[i].Group is { Length: > 0 } g ? g : null;
            if (sections.Count == 0 || group != current)
            {
                sections.Add((group, []));
                current = group;
            }

            sections[^1].Items.Add(i);
        }

        return sections;
    }
}
