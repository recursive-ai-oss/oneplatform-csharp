using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using OnePlatform.Shell;

namespace OnePlatform;

/// <summary>
/// The form pickers on iOS (developer.apple.com: <c>UIDatePicker</c>, <c>UITableView</c>, <c>UINavigationController</c>,
/// <c>UIPopoverPresentationController</c>). Each pick is a navigation controller with Cancel (and Done where the answer is not a single tap)
/// presented over the app's top view controller: a page sheet on phones, a popover on a tablet when an anchor is given. A swipe down
/// ends the pick as cancelled. A day is shown as the inline calendar, a time as wheels, and the picker's time zone is GMT so the wall-clock
/// value the app gave comes back unchanged whatever the device's zone is. The lists use sections for groups, grey rows for disabled items
/// that cannot be selected, and check marks.
/// </summary>
internal static class IosPickers
{
    private const int ModeTime = 0, ModeDate = 1, ModeDateTime = 2;
    private const int StyleWheels = 1, StyleInline = 3;

    private static nint s_class;
    private static Active? s_active;
    private static Active? s_last;
    private static nint s_delegate;
    private static readonly object Gate = new();

    private sealed class Active
    {
        public nint Nav, Controller, Delegate, Picker, Table;
        public TaskCompletionSource<DateTime?>? Date;
        public TaskCompletionSource<IReadOnlyList<int>?>? Options;
        public OptionPickerOptions? Items;
        public List<(string? Title, List<int> Items)> Sections = [];
        public HashSet<int> Chosen = [];
        public bool Finished;
    }

    private static Active? Current => s_active ?? s_last;

    private static unsafe nint DelegateClass()
    {
        lock (Gate)
        {
            return s_class != 0
                ? s_class
                : s_class = IosObjc.DefineClass("OnePlatformPickerDelegate", "NSObject",
                    ["UITableViewDataSource", "UITableViewDelegate", "UIAdaptivePresentationControllerDelegate"],
                    [
                        new("onePlatformDone:", (nint)(delegate* unmanaged<nint, nint, nint, void>)&Done, "v@:@"),
                        new("onePlatformCancel:", (nint)(delegate* unmanaged<nint, nint, nint, void>)&Cancel, "v@:@"),
                        new("presentationControllerDidDismiss:", (nint)(delegate* unmanaged<nint, nint, nint, void>)&Cancel, "v@:@"),
                        new("numberOfSectionsInTableView:", (nint)(delegate* unmanaged<nint, nint, nint, nint>)&SectionCount, "q@:@"),
                        new("tableView:numberOfRowsInSection:", (nint)(delegate* unmanaged<nint, nint, nint, nint, nint>)&RowCount, "q@:@q"),
                        new("tableView:titleForHeaderInSection:", (nint)(delegate* unmanaged<nint, nint, nint, nint, nint>)&SectionTitle, "@@:@q"),
                        new("tableView:cellForRowAtIndexPath:", (nint)(delegate* unmanaged<nint, nint, nint, nint, nint>)&CellFor, "@@:@@"),
                        new("tableView:willSelectRowAtIndexPath:", (nint)(delegate* unmanaged<nint, nint, nint, nint, nint>)&WillSelect, "@@:@@"),
                        new("tableView:didSelectRowAtIndexPath:", (nint)(delegate* unmanaged<nint, nint, nint, nint, void>)&DidSelect, "v@:@@"),
                    ]);
        }
    }

    // ---- date and time ----------------------------------------------------------------------------------------------------------

    public static Task<DateTime?> PickDate(DateTimePickerOptions o, CancellationToken cancellation)
    {
        var a = new Active { Date = new TaskCompletionSource<DateTime?>(TaskCreationOptions.RunContinuationsAsynchronously) };
        Begin(a, () => BuildDate(a, o), o.Anchor, 420);
        return Wait(a, a.Date!.Task, cancellation);
    }

    private static void BuildDate(Active a, DateTimePickerOptions o)
    {
        var mode = o.Kind switch { DateTimePickerKind.Time => ModeTime, DateTimePickerKind.DateTime => ModeDateTime, _ => ModeDate };
        var picker = IosObjc.Autorelease(IosObjc.Obj(IosObjc.Alloc(IosObjc.Cls("UIDatePicker")), IosObjc.Sel("initWithFrame:"), default(CGRect)));
        IosObjc.Void(picker, IosObjc.Sel("setDatePickerMode:"), (nint)mode);
        IosObjc.Void(picker, IosObjc.Sel("setPreferredDatePickerStyle:"), (nint)(mode == ModeTime ? StyleWheels : StyleInline));
        // GMT, so the wall-clock reading the app gave is the reading shown and returned, in any zone the device is set to.
        IosObjc.Void(picker, IosObjc.Sel("setTimeZone:"), IosObjc.Obj(IosObjc.Cls("NSTimeZone"), IosObjc.Sel("timeZoneForSecondsFromGMT:"), (nint)0));
        if (mode != ModeDate)
        {
            IosObjc.Void(picker, IosObjc.Sel("setMinuteInterval:"), (nint)PickerMath.MinuteInterval(o.StepSeconds));
        }

        if (o.Min is { } min)
        {
            IosObjc.Void(picker, IosObjc.Sel("setMinimumDate:"), NsDate(min));
        }

        if (o.Max is { } max)
        {
            IosObjc.Void(picker, IosObjc.Sel("setMaximumDate:"), NsDate(max));
        }

        var initial = o.Initial;
        if (o.Min is { } lo && initial < lo)
        {
            initial = lo;
        }

        if (o.Max is { } hi && initial > hi)
        {
            initial = hi;
        }

        IosObjc.Void(picker, IosObjc.Sel("setDate:animated:"), NsDate(initial), (byte)0);
        a.Picker = picker;
        var controller = NewController(a, o.Title, showDone: true);
        var view = IosObjc.Obj(controller, IosObjc.Sel("view"));
        IosObjc.Void(picker, IosObjc.Sel("setTranslatesAutoresizingMaskIntoConstraints:"), (byte)0);
        IosObjc.Void(view, IosObjc.Sel("addSubview:"), picker);
        var guide = IosObjc.Obj(view, IosObjc.Sel("safeAreaLayoutGuide"));
        foreach (var edge in new[] { "topAnchor", "leadingAnchor", "trailingAnchor" })
        {
            var c = IosObjc.Obj(IosObjc.Obj(picker, IosObjc.Sel(edge)), IosObjc.Sel("constraintEqualToAnchor:"), IosObjc.Obj(guide, IosObjc.Sel(edge)));
            IosObjc.Void(c, IosObjc.Sel("setActive:"), (byte)1);
        }
    }

    // A wall-clock reading as the instant that has the same reading in GMT.
    private static nint NsDate(DateTime wall) =>
        IosObjc.Obj(IosObjc.Cls("NSDate"), IosObjc.Sel("dateWithTimeIntervalSince1970:"), (DateTime.SpecifyKind(wall, DateTimeKind.Utc) - DateTime.UnixEpoch).TotalSeconds);

    // ---- a list of choices ------------------------------------------------------------------------------------------------------

    public static Task<IReadOnlyList<int>?> PickOptions(OptionPickerOptions o, CancellationToken cancellation)
    {
        var a = new Active { Options = new TaskCompletionSource<IReadOnlyList<int>?>(TaskCreationOptions.RunContinuationsAsynchronously), Items = o, Sections = PickerMath.Sections(o.Items), Chosen = [.. o.Selected] };
        Begin(a, () => BuildOptions(a, o), o.Anchor, Math.Clamp(60 + (o.Items.Count * 44) + (a.Sections.Count * 36), 200, 520));
        return Wait(a, a.Options!.Task, cancellation);
    }

    private static void BuildOptions(Active a, OptionPickerOptions o)
    {
        // Inset grouped (2) when there are headings, plain (0) otherwise.
        var grouped = a.Sections.Any(s => s.Title is not null);
        var table = IosObjc.Autorelease(IosObjc.Obj(IosObjc.Alloc(IosObjc.Cls("UITableView")), IosObjc.Sel("initWithFrame:style:"), default(CGRect), (nint)(grouped ? 2 : 0)));
        IosObjc.Void(table, IosObjc.Sel("setDataSource:"), a.Delegate);
        IosObjc.Void(table, IosObjc.Sel("setDelegate:"), a.Delegate);
        a.Table = table;
        var controller = NewController(a, o.Title, showDone: o.Multiple);
        IosObjc.Void(controller, IosObjc.Sel("setView:"), table);
    }

    // ---- shared -----------------------------------------------------------------------------------------------------------------

    // A view controller whose navigation bar has Cancel on the left and, where the answer is not one tap, Done on the right.
    private static nint NewController(Active a, string? title, bool showDone)
    {
        var controller = IosObjc.Autorelease(IosObjc.Obj(IosObjc.Alloc(IosObjc.Cls("UIViewController")), IosObjc.Sel("init")));
        a.Controller = controller;
        if (title is { Length: > 0 })
        {
            IosObjc.Void(controller, IosObjc.Sel("setTitle:"), IosObjc.NSString(title));
        }

        IosObjc.Void(IosObjc.Obj(controller, IosObjc.Sel("view")), IosObjc.Sel("setBackgroundColor:"), IosObjc.Obj(IosObjc.Cls("UIColor"), IosObjc.Sel("systemBackgroundColor")));
        var item = IosObjc.Obj(controller, IosObjc.Sel("navigationItem"));
        var cancel = IosObjc.Autorelease(IosObjc.Obj(IosObjc.Alloc(IosObjc.Cls("UIBarButtonItem")), IosObjc.Sel("initWithBarButtonSystemItem:target:action:"), (nint)1, a.Delegate, IosObjc.Sel("onePlatformCancel:")));
        IosObjc.Void(item, IosObjc.Sel("setLeftBarButtonItem:"), cancel);
        if (showDone)
        {
            var done = IosObjc.Autorelease(IosObjc.Obj(IosObjc.Alloc(IosObjc.Cls("UIBarButtonItem")), IosObjc.Sel("initWithBarButtonSystemItem:target:action:"), (nint)0, a.Delegate, IosObjc.Sel("onePlatformDone:")));
            IosObjc.Void(item, IosObjc.Sel("setRightBarButtonItem:"), done);
        }

        return controller;
    }

    // Builds the sheet on the main thread and presents it. A failure ends the pick through its task.
    private static void Begin(Active a, Action build, PickerAnchor? anchor, double height)
    {
        lock (Gate)
        {
            if (s_active is not null)
            {
                throw new InvalidOperationException("A picker is already showing.");
            }

            s_active = a;
        }

        IosObjc.OnMain(() =>
        {
            try
            {
                var top = Top();
                if (top == 0)
                {
                    Fail(a, new ShellUnavailableException("Picker", "the app has no window to show it over"));
                    return;
                }

                // One delegate object for every pick: UIKit holds it weakly and may still ask it a question while a sheet slides away.
                a.Delegate = s_delegate != 0 ? s_delegate : s_delegate = IosObjc.Obj(IosObjc.Alloc(DelegateClass()), IosObjc.Sel("init"));
                build();
                var nav = IosObjc.Autorelease(IosObjc.Obj(IosObjc.Alloc(IosObjc.Cls("UINavigationController")), IosObjc.Sel("initWithRootViewController:"), a.Controller));
                a.Nav = nav;
                var view = IosUi.View;
                var pad = IosObjc.Int(IosObjc.Obj(IosObjc.Cls("UIDevice"), IosObjc.Sel("currentDevice")), IosObjc.Sel("userInterfaceIdiom")) == 1;
                if (pad && anchor is { } at && view != 0)
                {
                    // The anchor is in the window's pixels; UIKit places a popover in points.
                    var scale = Math.Max(1, IosObjc.Dbl(view, IosObjc.Sel("contentScaleFactor")));
                    IosObjc.Void(nav, IosObjc.Sel("setModalPresentationStyle:"), (nint)7);
                    IosObjc.Void(a.Controller, IosObjc.Sel("setPreferredContentSize:"), new CGSize { Width = 360, Height = height });
                    var popover = IosObjc.Obj(nav, IosObjc.Sel("popoverPresentationController"));
                    IosObjc.Void(popover, IosObjc.Sel("setSourceView:"), view);
                    IosObjc.Void(popover, IosObjc.Sel("setSourceRect:"), new CGRect { Origin = new CGPoint { X = at.X / scale, Y = at.Y / scale }, Size = new CGSize { Width = Math.Max(1, at.Width / scale), Height = Math.Max(1, at.Height / scale) } });
                }

                var presentation = IosObjc.Obj(nav, IosObjc.Sel("presentationController"));
                if (presentation != 0)
                {
                    IosObjc.Void(presentation, IosObjc.Sel("setDelegate:"), a.Delegate);
                }

                IosObjc.Void(top, IosObjc.Sel("presentViewController:animated:completion:"), nav, (byte)1, (nint)0);
            }
            catch (Exception e)
            {
                Fail(a, e);
            }
        });
    }

    /// <summary>The view controller a sheet can be presented from: the top of whatever the root already presents. Main thread.</summary>
    internal static nint Top()
    {
        if (IosUi.Window == 0)
        {
            return 0;
        }

        var c = IosObjc.Obj(IosUi.Window, IosObjc.Sel("rootViewController"));
        while (c != 0 && IosObjc.Obj(c, IosObjc.Sel("presentedViewController")) is var next and not 0)
        {
            c = next;
        }

        return c;
    }

    private static async Task<T> Wait<T>(Active a, Task<T> task, CancellationToken cancellation)
    {
        try
        {
            return await task.WaitAsync(cancellation).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Unlike a system file picker this sheet is ours, so it closes with the wait.
            IosObjc.OnMain(() => End(a, dismiss: true));
            throw;
        }
    }

    // Marks the pick over, clears the slot and, when asked, takes the sheet down. Main thread. True when this call ended it.
    private static bool End(Active a, bool dismiss)
    {
        lock (Gate)
        {
            if (a.Finished)
            {
                return false;
            }

            a.Finished = true;
            s_last = a;
            if (ReferenceEquals(s_active, a))
            {
                s_active = null;
            }
        }

        if (dismiss && a.Nav != 0)
        {
            IosObjc.Void(a.Nav, IosObjc.Sel("dismissViewControllerAnimated:completion:"), (byte)1, (nint)0);
        }

        return true;
    }

    private static void Fail(Active a, Exception e)
    {
        End(a, dismiss: false);
        a.Date?.TrySetException(e);
        a.Options?.TrySetException(e);
    }

    private static void Finish(Active a, DateTime? date, IReadOnlyList<int>? options)
    {
        if (End(a, dismiss: true))
        {
            a.Date?.TrySetResult(date);
            a.Options?.TrySetResult(options);
        }
    }

    // ---- delegate methods -------------------------------------------------------------------------------------------------------

    [UnmanagedCallersOnly]
    private static void Done(nint self, nint cmd, nint sender)
    {
        var a = s_active;
        if (a is null)
        {
            return;
        }

        if (a.Picker != 0)
        {
            var seconds = IosObjc.Dbl(IosObjc.Obj(a.Picker, IosObjc.Sel("date")), IosObjc.Sel("timeIntervalSince1970"));
            Finish(a, DateTime.SpecifyKind(DateTime.UnixEpoch.AddSeconds(Math.Round(seconds)), DateTimeKind.Unspecified), null);
        }
        else
        {
            Finish(a, null, [.. a.Chosen.Order()]);
        }
    }

    [UnmanagedCallersOnly]
    private static void Cancel(nint self, nint cmd, nint sender)
    {
        if (s_active is { } a)
        {
            Finish(a, null, null);
        }
    }

    [UnmanagedCallersOnly]
    private static nint SectionCount(nint self, nint cmd, nint table) => Current?.Sections.Count ?? 0;

    [UnmanagedCallersOnly]
    private static nint RowCount(nint self, nint cmd, nint table, nint section) =>
        Current is { } a && (ulong)section < (ulong)a.Sections.Count ? a.Sections[(int)section].Items.Count : 0;

    [UnmanagedCallersOnly]
    private static nint SectionTitle(nint self, nint cmd, nint table, nint section) =>
        Current is { } a && (ulong)section < (ulong)a.Sections.Count && a.Sections[(int)section].Title is { } t ? IosObjc.NSString(t) : 0;

    private static int ItemAt(Active a, nint path)
    {
        var section = (int)IosObjc.Int(path, IosObjc.Sel("section"));
        var row = (int)IosObjc.Int(path, IosObjc.Sel("row"));
        return (uint)section < (uint)a.Sections.Count && (uint)row < (uint)a.Sections[section].Items.Count ? a.Sections[section].Items[row] : -1;
    }

    [UnmanagedCallersOnly]
    private static nint CellFor(nint self, nint cmd, nint table, nint path)
    {
        var cell = IosObjc.Autorelease(IosObjc.Obj(IosObjc.Alloc(IosObjc.Cls("UITableViewCell")), IosObjc.Sel("initWithStyle:reuseIdentifier:"), (nint)0, (nint)0));
        if (Current is not { Items: { } o } a)
        {
            return cell;
        }

        var i = ItemAt(a, path);
        if (i < 0)
        {
            return cell;
        }

        var item = o.Items[i];
        var label = IosObjc.Obj(cell, IosObjc.Sel("textLabel"));
        IosObjc.Void(label, IosObjc.Sel("setText:"), IosObjc.NSString(item.Label));
        if (item.Disabled)
        {
            IosObjc.Void(label, IosObjc.Sel("setTextColor:"), IosObjc.Obj(IosObjc.Cls("UIColor"), IosObjc.Sel("tertiaryLabelColor")));
        }

        // UITableViewCellAccessoryCheckmark is 3.
        IosObjc.Void(cell, IosObjc.Sel("setAccessoryType:"), (nint)(a.Chosen.Contains(i) ? 3 : 0));
        return cell;
    }

    // Rows of disabled items cannot be selected: returning nil from willSelect is UIKit's way to refuse.
    [UnmanagedCallersOnly]
    private static nint WillSelect(nint self, nint cmd, nint table, nint path)
    {
        if (s_active is not { Items: { } o } a)
        {
            return 0;
        }

        var i = ItemAt(a, path);
        return i >= 0 && !o.Items[i].Disabled ? path : 0;
    }

    [UnmanagedCallersOnly]
    private static void DidSelect(nint self, nint cmd, nint table, nint path)
    {
        if (s_active is not { Items: { } o } a)
        {
            return;
        }

        var i = ItemAt(a, path);
        if (i < 0 || o.Items[i].Disabled)
        {
            return;
        }

        IosObjc.Void(table, IosObjc.Sel("deselectRowAtIndexPath:animated:"), path, (byte)1);
        if (!o.Multiple)
        {
            Finish(a, null, [i]);
            return;
        }

        if (!a.Chosen.Remove(i))
        {
            a.Chosen.Add(i);
        }

        IosObjc.Void(table, IosObjc.Sel("reloadData"));
    }
}
