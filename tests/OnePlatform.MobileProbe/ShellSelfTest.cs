using System.Text;
using OnePlatform.Shell;

namespace OnePlatform.MobileProbe;

/// <summary>
/// One run of the phone file pickers or notifications, reported as <c>probe: shell</c> lines. The system sheet is shown and someone (the
/// check script, through the emulator's or simulator's input) answers it; the result is then read back: names, sizes, types and the
/// first bytes, a saved file written and read again, a folder listed. Modes: <c>open</c>, <c>openmany</c>, <c>openimage</c>, <c>save</c>,
/// <c>folder</c>, <c>notify</c>, and the saved-address runs <c>persist</c>, <c>reopen</c>, <c>listpersisted</c>, <c>forgetaddr</c>. The service is driven from the loop's thread, a turn at a time through <see cref="Step"/>.
/// </summary>
internal sealed class ShellSelfTest
{
    /// <summary>Written by the notification run; a later start without arguments then listens for notification choices.</summary>
    public static string MarkerPath => Path.Combine(Path.GetTempPath(), "oneplatform-probe-listen");

    private readonly string _mode;
    private readonly string _id;
    private MobileShell? _shell;
    private Task? _task;

    public ShellSelfTest(string mode, string id)
    {
        _mode = mode;
        _id = id;
    }

    /// <summary>True once the run has reported its outcome.</summary>
    public bool Done { get; private set; }

    /// <summary>Starts the operation on the first call and reports when it has finished.</summary>
    public void Step()
    {
        if (Done)
        {
            return;
        }

        try
        {
            if (_task is null)
            {
                _shell = MobileShell.Open();
                _shell.ActionInvoked += (id, action) => Console.WriteLine($"probe: shell action {id} {action}");
                _task = Start(_shell);
                Console.WriteLine("probe: shell started " + _mode);
                return;
            }

            if (!_task.IsCompleted)
            {
                return;
            }

            _task.GetAwaiter().GetResult();
            Done = _mode is not ("notify" or "watch" or "listen");
            if (Done)
            {
                Console.WriteLine("probe: shell done " + _mode);
            }
            else
            {
                _task = Task.Delay(Timeout.Infinite);
            }
        }
        catch (Exception e)
        {
            Done = true;
            Console.WriteLine($"probe: shell FAILED {_mode} {e.GetType().Name}: {e.Message}");
        }
    }

    private Task Start(MobileShell shell) => _mode switch
    {
        "open" => Report(shell.OpenFileAsync()),
        "openmany" => Report(shell.OpenFileAsync(new FileChooserOptions { Multiple = true })),
        "opentext" => Report(shell.OpenFileAsync(new FileChooserOptions { Filters = [new FileFilter { Name = "Text", Globs = ["*.txt"], MimeTypes = ["text/plain"] }] })),
        "openimage" => Report(shell.OpenFileAsync(new FileChooserOptions { Multiple = true, Filters = [new FileFilter { Name = "Pictures", Globs = ["*.png", "*.jpg"], MimeTypes = ["image/*"] }] })),
        "save" => Report(shell.SaveFileAsync(new FileChooserOptions { CurrentName = "oneplatform-saved.txt", Filters = [new FileFilter { Name = "Text", Globs = ["*.txt"] }] })),
        "folder" => Report(shell.OpenFolderAsync()),
        "notify" => Notify(shell),
        "listen" => Task.Delay(Timeout.Infinite),
        "persist" => Persist(shell, forget: false),
        "forget" => Persist(shell, forget: true),
        "reopen" => Reopen(shell),
        "listpersisted" => ListPersisted(shell),
        "forgetaddr" => ForgetAddress(shell),
        "capture" => Capture(shell, new CaptureOptions()),
        "capturevideo" => Capture(shell, new CaptureOptions { Kind = CaptureKind.Video, MaxDuration = TimeSpan.FromSeconds(3) }),
        "date" => PickDate(DateTimePickerKind.Date),
        "time" => PickDate(DateTimePickerKind.Time),
        "datetime" => PickDate(DateTimePickerKind.DateTime),
        "month" => PickDate(DateTimePickerKind.Month),
        "week" => PickDate(DateTimePickerKind.Week),
        "option" => PickOptions(multiple: false),
        "optionsmany" => PickOptions(multiple: true),
        "color" => PickColor(),
        "locate" => Locate(),
        "watch" => Watch(),
        "bio" => Bio(allowCredential: false),
        "biocredential" => Bio(allowCredential: true),
        "biostatus" => BioStatus(),
        _ => throw new ArgumentException("unknown shell mode " + _mode),
    };

    private static async Task Report(Task<FileChooserResult> pending)
    {
        var result = await pending.ConfigureAwait(false);
        Console.WriteLine($"probe: shell result cancelled={result.Cancelled} count={result.Files.Count}");
        foreach (var f in result.Files)
        {
            Console.WriteLine($"probe: shell item uri={f.Uri} name={f.Name} length={f.Length?.ToString() ?? "?"} type={f.MimeType ?? "?"} folder={f.IsFolder} path={f.Path ?? "-"}");
            if (f.IsFolder)
            {
                foreach (var child in f.List())
                {
                    Console.WriteLine($"probe: shell entry name={child.Name} length={child.Length?.ToString() ?? "?"} folder={child.IsFolder}");
                }
            }
            else if (f.Name.StartsWith("oneplatform-saved", StringComparison.Ordinal))
            {
                using (var w = f.OpenWrite())
                {
                    w.Write(Encoding.UTF8.GetBytes("saved by the probe"));
                }

                using var r = new StreamReader(f.OpenRead());
                Console.WriteLine("probe: shell readback " + await r.ReadToEndAsync().ConfigureAwait(false));
            }
            else
            {
                using var s = f.OpenRead();
                var buffer = new byte[32];
                var n = s.Read(buffer);
                Console.WriteLine($"probe: shell head {f.Name} {n} bytes seekable={s.CanSeek} " + Convert.ToHexString(buffer, 0, Math.Min(n, 16)));
            }
        }
    }

    // The form pickers. The start values are fixed so the check scripts know what a tap on "next day" or a given row must give.
    private static async Task PickDate(DateTimePickerKind kind)
    {
        var options = new DateTimePickerOptions
        {
            Kind = kind,
            Initial = new DateTime(2026, 3, 15, 14, 30, 0),
            Min = new DateTime(2026, 3, 1),
            Max = new DateTime(2026, 3, 31, 23, 59, 0),
            StepSeconds = 300,
            Title = "Pick a " + kind,
        };
        var result = await SystemPickers.PickDateTimeAsync(options).ConfigureAwait(false);
        Console.WriteLine("probe: shell pick " + kind + " " + (result is { } v ? "value=" + v.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture) : "cancelled"));
    }

    private static async Task PickOptions(bool multiple)
    {
        var options = new OptionPickerOptions
        {
            Items = [new("Apple"), new("Pear", Disabled: true), new("Leek", Group: "Vegetables"), new("Kale", Group: "Vegetables"), new("Plum", Group: "Stone fruit", Disabled: true), new("Cherry", Group: "Stone fruit")],
            Selected = [0],
            Multiple = multiple,
            Title = "Pick " + (multiple ? "some" : "one"),
        };
        var result = await SystemPickers.PickOptionsAsync(options).ConfigureAwait(false);
        Console.WriteLine("probe: shell pick options " + (result is null ? "cancelled" : "indexes=" + string.Join(',', result)));
    }

    private static async Task PickColor()
    {
        var result = await ColorChooser.PickAsync(new ColorChooserOptions { Initial = new ColorRgba(255, 0, 0), AllowAlpha = false, Title = "Pick a colour" }).ConfigureAwait(false);
        Console.WriteLine("probe: shell pick color " + (result.Cancelled ? "cancelled" : $"value=#{result.Color.R:X2}{result.Color.G:X2}{result.Color.B:X2}"));
    }

    private static async Task Capture(MobileShell shell, CaptureOptions options)
    {
        try
        {
            using var file = await shell.CaptureAsync(options).ConfigureAwait(false);
            if (file is null)
            {
                Console.WriteLine("probe: shell capture cancelled");
                return;
            }

            using var s = file.OpenRead();
            var buffer = new byte[16];
            var n = s.Read(buffer);
            Console.WriteLine($"probe: shell capture name={file.Name} length={file.Length?.ToString() ?? "?"} type={file.MimeType ?? "?"} head={Convert.ToHexString(buffer, 0, n)}");
        }
        catch (PermissionDeniedException e)
        {
            Console.WriteLine($"probe: shell capture denied {e.Permission} {e.Status}");
        }
        catch (ShellUnavailableException e)
        {
            Console.WriteLine($"probe: shell capture unavailable: {e.Message}");
        }
    }

    private static async Task Locate()
    {
        try
        {
            var p = await Geolocation.GetCurrentAsync(new GeolocationOptions { EnableHighAccuracy = true, Timeout = TimeSpan.FromSeconds(60) }).ConfigureAwait(false);
            Console.WriteLine($"probe: shell position {Fmt(p)}");
        }
        catch (PermissionDeniedException e)
        {
            Console.WriteLine($"probe: shell location denied {e.Status}");
        }
        catch (ShellUnavailableException e)
        {
            Console.WriteLine($"probe: shell location unavailable: {e.Message}");
        }
        catch (GeolocationException e)
        {
            Console.WriteLine($"probe: shell location failed {e.Code}");
        }
    }

    private GeoWatch? _watch;

    private Task Watch()
    {
        _watch = Geolocation.Watch(p => Console.WriteLine($"probe: shell watch {Fmt(p)}"), e => Console.WriteLine($"probe: shell watch error {e.GetType().Name}: {e.Message}"));
        return Task.CompletedTask;
    }

    private static string Fmt(GeoPosition p) =>
        FormattableString.Invariant($"lat={p.Latitude:0.####} lon={p.Longitude:0.####} acc={p.Accuracy:0.#} alt={p.Altitude?.ToString("0.#") ?? "-"} heading={p.Heading?.ToString("0.#") ?? "-"} speed={p.Speed?.ToString("0.#") ?? "-"} age={(DateTimeOffset.UtcNow - p.Timestamp).TotalSeconds:0}s");

    private static async Task Bio(bool allowCredential)
    {
        var options = new UserPresenceOptions { AllowDeviceCredential = allowCredential, Title = "OnePlatform probe" };
        Console.WriteLine($"probe: shell bio can={UserPresence.CanConfirm(options)}");
        var result = await UserPresence.ConfirmAsync("Confirm it is you", options).ConfigureAwait(false);
        Console.WriteLine($"probe: shell bio result={result}");
    }

    private static Task BioStatus()
    {
        Console.WriteLine($"probe: shell bio can={UserPresence.CanConfirm()}");
        return Task.CompletedTask;
    }

    // A file picked with a grant that outlives the process; with forget the grant is given back at once.
    private static async Task Persist(MobileShell shell, bool forget)
    {
        var result = await shell.OpenFileAsync(new FileChooserOptions(), persist: true).ConfigureAwait(false);
        foreach (var f in result.Files)
        {
            Console.WriteLine($"probe: shell persisted uri={f.Uri} address={(f.PersistentAddress is null ? "-" : "saved")} problem={f.PersistProblem?.ToString() ?? "-"}");
            if (f.PersistentAddress is { } address)
            {
                File.WriteAllText(AddressPath, address);
            }

            if (forget)
            {
                await shell.ForgetAsync(f).ConfigureAwait(false);
                Console.WriteLine("probe: shell forgot " + f.Name);
            }
        }
    }

    private static string AddressPath => Path.Combine(Path.GetTempPath(), "oneplatform-probe-address");

    // After a restart: the saved address opens the item again and its content reads; a gone grant or file is a typed error.
    private static async Task Reopen(MobileShell shell)
    {
        var address = File.ReadAllText(AddressPath);
        try
        {
            using var f = await shell.ReopenAsync(address).ConfigureAwait(false);
            using var s = f.OpenRead();
            var buffer = new byte[64];
            var n = s.Read(buffer);
            Console.WriteLine($"probe: shell reopened name={f.Name} length={f.Length?.ToString() ?? "?"} type={f.MimeType ?? "?"} text={System.Text.Encoding.UTF8.GetString(buffer, 0, n).Trim()} again={(f.PersistentAddress is null ? "no" : "yes")}");
        }
        catch (PersistedAccessException e)
        {
            Console.WriteLine($"probe: shell reopen failed {e.Problem}: {e.Message}");
        }
        catch (IOException e)
        {
            Console.WriteLine($"probe: shell reopen io {e.GetType().Name}: {e.Message}");
        }
    }

    private static async Task ListPersisted(MobileShell shell)
    {
        var items = await shell.ListPersistedAsync().ConfigureAwait(false);
        Console.WriteLine($"probe: shell persisted count={items.Count}");
        foreach (var f in items)
        {
            Console.WriteLine($"probe: shell persisted item name={f.Name} address={(f.PersistentAddress is null ? "-" : "saved")}");
            f.Dispose();
        }
    }

    private static async Task ForgetAddress(MobileShell shell)
    {
        await shell.ForgetAsync(File.ReadAllText(AddressPath)).ConfigureAwait(false);
        Console.WriteLine("probe: shell forgot address");
    }

    private async Task Notify(MobileShell shell)
    {
        // A tap on the notification after the process has died starts the app without arguments; this file tells the next start to listen.
        File.WriteAllText(MarkerPath, "listen");
        try
        {
            await shell.ShowAsync(new DesktopNotification
            {
                Id = _id,
                Title = "OnePlatform probe",
                Body = "Tap me or a button",
                DefaultAction = "open",
                Buttons = [new NotificationButton("Reply", "reply")],
            }).ConfigureAwait(false);
            Console.WriteLine("probe: shell notification shown " + _id);
        }
        catch (NotificationPermissionException e)
        {
            Console.WriteLine($"probe: shell notification denied {e.Status}: {e.Message}");
        }
    }
}
