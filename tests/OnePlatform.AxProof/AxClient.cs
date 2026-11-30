using System.Runtime.InteropServices;
using System.Text;

namespace OnePlatform.Tests;

/// <summary>An accessibility client written against the system's AXUIElement API, as an assistive technology uses it.</summary>
internal static unsafe partial class AxClient
{
    private const string AS = "/System/Library/Frameworks/ApplicationServices.framework/ApplicationServices";
    private const string CF = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private const uint Utf8 = 0x08000100;

    [LibraryImport(AS)] private static partial byte AXIsProcessTrusted();
    [LibraryImport(AS)] private static partial nint AXUIElementCreateApplication(int pid);
    [LibraryImport(AS)] private static partial int AXUIElementCopyAttributeValue(nint el, nint attr, out nint value);
    [LibraryImport(AS)] private static partial int AXUIElementSetAttributeValue(nint el, nint attr, nint value);
    [LibraryImport(AS)] private static partial int AXUIElementCopyActionNames(nint el, out nint names);
    [LibraryImport(AS)] private static partial int AXUIElementPerformAction(nint el, nint action);
    [LibraryImport(AS)] private static partial int AXUIElementCopyElementAtPosition(nint app, float x, float y, out nint el);
    [LibraryImport(AS)] private static partial byte AXValueGetValue(nint v, int type, double* outp);
    [LibraryImport(AS)] private static partial int AXObserverCreate(int pid, delegate* unmanaged<nint, nint, nint, nint, void> cb, out nint obs);
    [LibraryImport(AS)] private static partial int AXObserverAddNotification(nint obs, nint el, nint note, nint refcon);
    [LibraryImport(AS)] private static partial nint AXObserverGetRunLoopSource(nint obs);
    [LibraryImport(CF)] private static partial nint CFStringCreateWithCString(nint alloc, byte* s, uint enc);
    [LibraryImport(CF)] private static partial nint CFStringGetLength(nint s);
    [LibraryImport(CF)] private static partial byte CFStringGetCString(nint s, byte* buf, nint size, uint enc);
    [LibraryImport(CF)] private static partial nint CFGetTypeID(nint o);
    [LibraryImport(CF)] private static partial nint CFStringGetTypeID();
    [LibraryImport(CF)] private static partial nint CFArrayGetTypeID();
    [LibraryImport(CF)] private static partial nint CFNumberGetTypeID();
    [LibraryImport(CF)] private static partial nint CFArrayGetCount(nint a);
    [LibraryImport(CF)] private static partial nint CFArrayGetValueAtIndex(nint a, nint i);
    [LibraryImport(CF)] private static partial byte CFNumberGetValue(nint n, int type, double* outp);
    [LibraryImport(CF)] private static partial nint CFNumberCreate(nint alloc, int type, long* v);
    [LibraryImport(CF)] private static partial nint CFRunLoopGetCurrent();
    [LibraryImport(CF)] private static partial void CFRunLoopAddSource(nint rl, nint src, nint mode);
    [LibraryImport(CF)] private static partial int CFRunLoopRunInMode(nint mode, double seconds, byte returnAfterHandled);

    private static nint s_mode;
    private static readonly List<string> Seen = [];

    private static nint S(string s)
    {
        var bytes = Encoding.UTF8.GetBytes(s + "\0");
        fixed (byte* p = bytes)
        {
            return CFStringCreateWithCString(0, p, Utf8);
        }
    }

    private static string? Str(nint cf)
    {
        if (cf == 0 || CFGetTypeID(cf) != CFStringGetTypeID())
        {
            return null;
        }

        var buf = stackalloc byte[4096];
        return CFStringGetCString(cf, buf, 4096, Utf8) != 0 ? Marshal.PtrToStringUTF8((nint)buf) : null;
    }

    private static nint Attr(nint el, string name) => AXUIElementCopyAttributeValue(el, S(name), out var v) == 0 ? v : 0;

    private static string Describe(nint v)
    {
        if (v == 0)
        {
            return "-";
        }

        if (CFGetTypeID(v) == CFStringGetTypeID())
        {
            return "\"" + Str(v) + "\"";
        }

        if (CFGetTypeID(v) == CFNumberGetTypeID())
        {
            double d;
            CFNumberGetValue(v, 13, &d);
            return d.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        return "<object>";
    }

    private static (double X, double Y, double W, double H) Frame(nint el)
    {
        var v = Attr(el, "AXFrame");
        var r = stackalloc double[4];
        return v != 0 && AXValueGetValue(v, 3, r) != 0 ? (r[0], r[1], r[2], r[3]) : default;
    }

    private static List<nint> Kids(nint el)
    {
        var list = new List<nint>();
        var a = Attr(el, "AXChildren");
        if (a != 0 && CFGetTypeID(a) == CFArrayGetTypeID())
        {
            for (nint i = 0, n = CFArrayGetCount(a); i < n; i++)
            {
                list.Add(CFArrayGetValueAtIndex(a, i));
            }
        }

        return list;
    }

    private static string Actions(nint el)
    {
        if (AXUIElementCopyActionNames(el, out var names) != 0 || names == 0)
        {
            return "";
        }

        var l = new List<string>();
        for (nint i = 0, n = CFArrayGetCount(names); i < n; i++)
        {
            l.Add(Str(CFArrayGetValueAtIndex(names, i)) ?? "?");
        }

        return string.Join(",", l);
    }

    private static void Walk(nint el, int depth, List<(string Id, nint El)> found)
    {
        var f = Frame(el);
        var id = Str(Attr(el, "AXIdentifier")) ?? "";
        Console.WriteLine($"{new string(' ', depth * 2)}{Str(Attr(el, "AXRole"))}/{Str(Attr(el, "AXSubrole")) ?? "-"} label={Describe(Attr(el, "AXDescription"))} title={Describe(Attr(el, "AXTitle"))} value={Describe(Attr(el, "AXValue"))} help={Describe(Attr(el, "AXHelp"))} frame=({f.X:0},{f.Y:0},{f.W:0},{f.H:0}) id={id} actions=[{Actions(el)}]");
        if (id.StartsWith("oneplatform-", StringComparison.Ordinal))
        {
            found.Add((id, el));
        }

        foreach (var k in Kids(el))
        {
            Walk(k, depth + 1, found);
        }
    }

    [UnmanagedCallersOnly]
    private static void OnNotification(nint obs, nint el, nint note, nint refcon) =>
        Seen.Add(Str(note) + " on " + (Str(Attr(el, "AXIdentifier")) ?? Str(Attr(el, "AXRole")) ?? "?"));

    private static void Pump(double seconds) => _ = CFRunLoopRunInMode(s_mode, seconds, 0);

    public static int Run(int pid)
    {
        var trusted = AXIsProcessTrusted() != 0;
        Console.WriteLine("AXIsProcessTrusted=" + trusted);
        if (!trusted)
        {
            Console.Error.WriteLine("This program is not allowed to use the Accessibility API; it has to be granted in System Settings, Privacy & Security, Accessibility.");
            return 3;
        }

        s_mode = S("kCFRunLoopDefaultMode");
        var app = AXUIElementCreateApplication(pid);
        Console.WriteLine("app role=" + Describe(Attr(app, "AXRole")) + " title=" + Describe(Attr(app, "AXTitle")));
        var windows = Attr(app, "AXWindows");
        Console.WriteLine("windows=" + (windows == 0 ? 0 : CFArrayGetCount(windows)));
        var found = new List<(string Id, nint El)>();
        Console.WriteLine("-- tree (the window only)");
        for (nint i = 0, n = windows == 0 ? 0 : CFArrayGetCount(windows); i < n; i++)
        {
            Walk(CFArrayGetValueAtIndex(windows, i), 0, found);
        }

        nint El(string id) => found.First(f => f.Id == id).El;

        _ = AXObserverCreate(pid, &OnNotification, out var obs);
        foreach (var n in new[] { "AXTitleChanged", "AXValueChanged", "AXFocusedUIElementChanged" })
        {
            foreach (var id in new[] { "oneplatform-2", "oneplatform-4", "oneplatform-3" })
            {
                _ = AXObserverAddNotification(obs, El(id), S(n), 0);
            }
        }

        CFRunLoopAddSource(CFRunLoopGetCurrent(), AXObserverGetRunLoopSource(obs), s_mode);

        var b = Frame(El("oneplatform-2"));
        var hit = AXUIElementCopyElementAtPosition(app, (float)(b.X + b.W / 2), (float)(b.Y + b.H / 2), out var hitEl);
        Console.WriteLine($"-- hit test at ({b.X + b.W / 2:0},{b.Y + b.H / 2:0}): status={hit} id={Str(Attr(hitEl, "AXIdentifier"))} role={Str(Attr(hitEl, "AXRole"))}");
        Console.WriteLine("-- AXPress on the button: " + AXUIElementPerformAction(El("oneplatform-2"), S("AXPress")));
        Pump(0.5);
        Console.WriteLine("   label now " + Describe(Attr(El("oneplatform-2"), "AXDescription")));
        Console.WriteLine("-- AXIncrement on the slider: " + AXUIElementPerformAction(El("oneplatform-4"), S("AXIncrement")));
        Pump(0.5);
        Console.WriteLine("   value now " + Describe(Attr(El("oneplatform-4"), "AXValue")));
        Console.WriteLine("-- set AXValue of the text field: " + AXUIElementSetAttributeValue(El("oneplatform-3"), S("AXValue"), S("Grace Hopper")));
        Pump(0.5);
        Console.WriteLine("   value now " + Describe(Attr(El("oneplatform-3"), "AXValue")));
        long one = 1;
        Console.WriteLine("-- set AXFocused on the text field: " + AXUIElementSetAttributeValue(El("oneplatform-3"), S("AXFocused"), CFNumberCreate(0, 4, &one)));
        Pump(0.5);
        Console.WriteLine("   focused element id=" + Str(Attr(Attr(app, "AXFocusedUIElement"), "AXIdentifier")));
        Console.WriteLine("-- notifications seen: " + (Seen.Count == 0 ? "none" : string.Join("; ", Seen)));
        return 0;
    }
}
