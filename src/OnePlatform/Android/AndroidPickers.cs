using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using OnePlatform.Shell;

namespace OnePlatform;

/// <summary>
/// The form pickers on Android: <c>DatePickerDialog</c>, <c>TimePickerDialog</c> (a day and then a time for both) and an <c>AlertDialog</c> list
/// (developer.android.com, "Pickers" and "Dialogs"), plus a colour dialog of our own since the framework has none. The dialogs are framework
/// classes shown by the package's activity, so no Material library is needed. One pick at a time.
/// </summary>
internal static class AndroidPickers
{
    private static int s_busy;

    private static AndroidActivityHost Host() =>
        AndroidActivityHost.Current is { HasFormPickers: true } host
            ? host
            : throw new MobileCapabilityException("The form pickers", "the package's activity class with the picker hooks (build/android/OnePlatformActivity.dex of this version)");

    // Runs one dialog: the reply text, with "back out" as the empty string and a failure as "!reason".
    private static async Task<string?> Run(Func<AndroidActivityHost, Task<string>> start, Action<AndroidActivityHost, Task<string>> abandon, CancellationToken cancellation)
    {
        var host = Host();
        if (Interlocked.CompareExchange(ref s_busy, 1, 0) != 0)
        {
            throw new InvalidOperationException("A picker is already showing.");
        }

        try
        {
            var pending = start(host);
            string reply;
            try
            {
                reply = await pending.WaitAsync(cancellation).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                host.RunOnAppThread(() => abandon(host, pending));
                throw;
            }

            if (reply.StartsWith('!'))
            {
                throw new ShellUnavailableException("Picker", reply[1..]);
            }

            return reply.Length == 0 ? null : reply;
        }
        finally
        {
            Volatile.Write(ref s_busy, 0);
        }
    }

    private static void Abandon(AndroidActivityHost host, Task<string> task) => host.AbandonPick(task);

    public static async Task<DateTime?> PickDate(DateTimePickerOptions o, CancellationToken cancellation)
    {
        var kind = o.Kind switch { DateTimePickerKind.Time => 1, DateTimePickerKind.DateTime => 2, _ => 0 };
        var reply = await Run(h => h.PickDate(kind, PickerMath.Format(o.Initial), PickerMath.Format(o.Min), PickerMath.Format(o.Max), o.Title ?? "", out _), Abandon, cancellation).ConfigureAwait(false);
        if (reply is null)
        {
            return null;
        }

        return reply.StartsWith("ok:", StringComparison.Ordinal) && PickerMath.TryParse(reply[3..], out var value)
            ? value
            : throw new ShellUnavailableException("Date and time picker", "a date the dialog could not give back (" + (reply.Length > 40 ? reply[..40] : reply) + ")");
    }

    public static async Task<IReadOnlyList<int>?> PickOptions(OptionPickerOptions o, CancellationToken cancellation)
    {
        var reply = await Run(h => h.PickOptions(PickerMath.EncodeItems(o), o.Multiple, o.Title ?? "", out _), Abandon, cancellation).ConfigureAwait(false);
        if (reply is null)
        {
            return null;
        }

        return PickerMath.ParseIndexes(reply) ?? throw new ShellUnavailableException("Option picker", "an answer of item numbers the dialog could not give back");
    }

    public static async Task<ColorChooserResult> PickColor(ColorChooserOptions o, CancellationToken cancellation = default)
    {
        var c = o.Initial;
        var argb = (c.A << 24) | (c.R << 16) | (c.G << 8) | c.B;
        var reply = await Run(h => h.PickColor(argb, o.AllowAlpha, o.Title ?? "", out _), Abandon, cancellation).ConfigureAwait(false);
        if (reply is null)
        {
            return new ColorChooserResult(true, o.Initial);
        }

        if (reply.Length != 11 || !reply.StartsWith("ok:", StringComparison.Ordinal) || !uint.TryParse(reply.AsSpan(3), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var v))
        {
            throw new ShellUnavailableException("Colour chooser", "a colour the dialog could not give back");
        }

        return new ColorChooserResult(false, new ColorRgba((byte)(v >> 16), (byte)(v >> 8), (byte)v, o.AllowAlpha ? (byte)(v >> 24) : (byte)255));
    }
}
