using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace OnePlatform.Shell;

/// <summary>How <see cref="WindowsDesktop.ShowAsync"/> delivers a notification.</summary>
internal enum NotificationPath
{
    /// <summary>A shell balloon from the notification area (<c>Shell_NotifyIcon</c>): works for any app, has no buttons.</summary>
    Balloon,

    /// <summary>A toast from <c>ToastNotificationManager</c>: needs a package identity, has buttons.</summary>
    Toast,
}

internal static class NotificationPaths
{
    /// <summary>
    /// The path for a notification. Buttons need a toast and a toast needs the process to have a package identity (Microsoft Learn,
    /// "ToastNotificationManager.CreateToastNotifier"), so a packaged app with buttons gets a toast and an unpackaged one gets the typed error.
    /// A notification without buttons stays a balloon for every app, so its click still arrives through the notification-area icon.
    /// </summary>
    /// <exception cref="ShellUnavailableException">The notification has buttons and the process has no package identity.</exception>
    public static NotificationPath Choose(bool packaged, bool hasButtons)
    {
        if (!hasButtons)
        {
            return NotificationPath.Balloon;
        }

        return packaged
            ? NotificationPath.Toast
            : throw new ShellUnavailableException("Notification buttons", "a balloon notification has no buttons or reply field, and this process has no package identity to show a toast with; use DefaultAction, or run the app packaged (MSIX or a sparse package) for actions");
    }
}

/// <summary>
/// A toast with action buttons, through the WinRT <c>Windows.UI.Notifications</c> classes by raw COM (the same way <see cref="ToastSettingProbe"/> asks
/// for the setting). A click on the toast or a button arrives on a thread-pool thread through the toast's <c>Activated</c> event, which works
/// while the app runs; Windows starting a closed app for a click needs a COM activator, which is not provided.
/// </summary>
internal static unsafe partial class WindowsToast
{
    // Interface ids (windows.ui.notifications.h, windows.data.xml.dom.h). Vtable slots count IUnknown (3) and IInspectable (3).
    private static readonly Guid s_managerStatics = new("50ac103f-d235-4598-bbef-98fe4d1a3ad4");
    private static readonly Guid s_toastFactory = new("04124b20-82c6-4229-b109-fd9ed4662b53");
    private static readonly Guid s_xmlDocumentIO = new("6cd0e74e-ee65-4489-9ebf-ca43e87ba637");
    private static readonly Guid s_xmlDocument = new("f7f3a506-1e87-42d6-bcfb-b8c809fa5494");
    private static readonly Guid s_activatedArgs = new("e3bf92f3-c197-436f-8265-0625824f8dac");
    private static readonly Guid s_unknown = new("00000000-0000-0000-c000-000000000046");
    private static readonly Guid s_agile = new("94ea2b94-e9cc-49e0-c0ff-ee64ca8f5b90");

    /// <summary>The id of <c>TypedEventHandler&lt;ToastNotification, Object&gt;</c>, derived from its signature; a test checks it.</summary>
    internal static readonly Guid s_activatedHandler = new("ab54de2d-97d9-5528-b6ad-105afe156530");

    private const int QueryInterfaceSlot = 0, ReleaseSlot = 2;
    private const int CreateToastNotifierSlot = 6, HideSlot = 7, ShowSlot = 6;
    private const int LoadXmlSlot = 6, CreateToastSlot = 6, GetArgumentsSlot = 6;

    // IToastNotification after IInspectable: get_Content 6, put/get_ExpirationTime 7-8, add/remove_Dismissed 9-10,
    // add/remove_Activated 11-12, add/remove_Failed 13-14.
    private const int AddActivatedSlot = 11, RemoveActivatedSlot = 12;
    private const int ENoInterface = unchecked((int)0x80004002), ENotImpl = unchecked((int)0x80004001);
    private const int ErrorInsufficientBuffer = 122;

    [LibraryImport("kernel32.dll")]
    private static partial int GetCurrentPackageFullName(ref uint length, char* name);

    [LibraryImport("combase.dll")]
    private static partial int RoGetActivationFactory(nint classId, in Guid iid, out nint factory);

    [LibraryImport("combase.dll")]
    private static partial int RoActivateInstance(nint classId, out nint instance);

    [LibraryImport("combase.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int WindowsCreateString(string source, uint length, out nint hstring);

    [LibraryImport("combase.dll")]
    private static partial int WindowsDeleteString(nint hstring);

    [LibraryImport("combase.dll")]
    private static partial char* WindowsGetStringRawBuffer(nint hstring, out uint length);

    /// <summary>Whether this process has a package identity (a full MSIX package or a sparse package granted to it): <c>GetCurrentPackageFullName</c> finds a name.</summary>
    public static bool IsPackaged()
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        uint length = 0;
        try
        {
            // APPMODEL_ERROR_NO_PACKAGE (15700) when there is none; ERROR_INSUFFICIENT_BUFFER when there is a name to size the buffer for.
            return GetCurrentPackageFullName(ref length, null) == ErrorInsufficientBuffer;
        }
        catch (Exception e) when (e is EntryPointNotFoundException or DllNotFoundException)
        {
            return false; // a Windows older than 8 has no package identities
        }
    }

    // ---- the toast XML ---------------------------------------------------------------------------------------------------------------

    private const string ArgumentsKey = "oneplatform-toast=", ActionKey = "&action=";

    /// <summary>The argument string a toast or one of its buttons carries: the notification id and the action, escaped.</summary>
    internal static string Arguments(string id, string action) => ArgumentsKey + Uri.EscapeDataString(id) + ActionKey + Uri.EscapeDataString(action);

    /// <summary>Reads back what <see cref="Arguments"/> wrote; false for any other string.</summary>
    internal static bool TryParseArguments(string? arguments, out string id, out string action)
    {
        id = action = "";
        if (arguments is null || !arguments.StartsWith(ArgumentsKey, StringComparison.Ordinal))
        {
            return false;
        }

        var split = arguments.IndexOf(ActionKey, StringComparison.Ordinal);
        if (split < 0)
        {
            return false;
        }

        try
        {
            id = Uri.UnescapeDataString(arguments[ArgumentsKey.Length..split]);
            action = Uri.UnescapeDataString(arguments[(split + ActionKey.Length)..]);
            return true;
        }
        catch (UriFormatException)
        {
            return false;
        }
    }

    /// <summary>
    /// The toast content: the generic template with a title, a body and one foreground-activation action per button (Microsoft Learn,
    /// "Toast content schema"). The toast's own <c>launch</c> argument and each button's arguments name the notification and the action.
    /// </summary>
    internal static string BuildXml(DesktopNotification n)
    {
        var sb = new StringBuilder("<toast launch=\"");
        Escape(sb, Arguments(n.Id, n.DefaultAction ?? "default"));
        sb.Append("\" activationType=\"foreground\"");
        if (n.Buttons.Count == 0)
        {
            sb.Append(" scenario=\"default\"");
        }

        sb.Append("><visual><binding template=\"ToastGeneric\"><text>");
        Escape(sb, n.Title);
        sb.Append("</text>");
        if (!string.IsNullOrEmpty(n.Body))
        {
            sb.Append("<text>");
            Escape(sb, n.Body);
            sb.Append("</text>");
        }

        sb.Append("</binding></visual>");
        if (n.Priority == NotificationPriority.Low)
        {
            sb.Append("<audio silent=\"true\"/>");
        }

        if (n.Buttons.Count > 0)
        {
            sb.Append("<actions>");
            foreach (var b in n.Buttons)
            {
                sb.Append("<action content=\"");
                Escape(sb, b.Label);
                sb.Append("\" arguments=\"");
                Escape(sb, Arguments(n.Id, b.Action));
                sb.Append("\" activationType=\"foreground\"/>");
            }

            sb.Append("</actions>");
        }

        return sb.Append("</toast>").ToString();
    }

    private static void Escape(StringBuilder sb, string text)
    {
        foreach (var c in text)
        {
            switch (c)
            {
                case '&': sb.Append("&amp;"); break;
                case '<': sb.Append("&lt;"); break;
                case '>': sb.Append("&gt;"); break;
                case '"': sb.Append("&quot;"); break;
                case '\'': sb.Append("&apos;"); break;
                case < ' ' and not ('\t' or '\n' or '\r'): break; // not allowed in XML 1.0
                default: sb.Append(c); break;
            }
        }
    }

    // ---- showing ---------------------------------------------------------------------------------------------------------------------

    /// <summary>One toast on screen (or in the action center) that still reports its activations.</summary>
    internal sealed class Entry
    {
        public nint Toast;
        public long Token;
        public string Id = "";
        public string? DefaultAction;
        public Action<string, string>? Activated;
        public bool Removed;

        /// <summary>Stops reporting and lets go of the toast.</summary>
        public void Detach()
        {
            Removed = true;
            Activated = null;
            if (Toast != 0)
            {
                _ = ((delegate* unmanaged[Stdcall]<nint, long, int>)(*(nint**)Toast)[RemoveActivatedSlot])(Toast, Token);
                _ = ((delegate* unmanaged[Stdcall]<nint, uint>)(*(nint**)Toast)[ReleaseSlot])(Toast);
                Toast = 0;
            }
        }
    }

    /// <summary>Shows the toast for <paramref name="n"/> and reports its activations through <paramref name="activated"/> (id, action), on a thread-pool thread.</summary>
    /// <exception cref="ShellUnavailableException">Windows refused a step; the message names it.</exception>
    public static Entry Show(DesktopNotification n, Action<string, string> activated)
    {
        var entry = Create(n, activated);
        nint statics = 0, notifier = 0;
        try
        {
            statics = Factory("Windows.UI.Notifications.ToastNotificationManager", s_managerStatics);
            Check(((delegate* unmanaged[Stdcall]<nint, nint*, int>)(*(nint**)statics)[CreateToastNotifierSlot])(statics, &notifier), "get the toast notifier for this package");
            Check(((delegate* unmanaged[Stdcall]<nint, nint, int>)(*(nint**)notifier)[ShowSlot])(notifier, entry.Toast), "show the toast");
            return entry;
        }
        catch
        {
            entry.Detach();
            throw;
        }
        finally
        {
            ReleaseAll(notifier, statics);
        }
    }

    /// <summary>Makes the toast for <paramref name="n"/> and listens for its activations, without showing it (no package identity needed).</summary>
    /// <exception cref="ShellUnavailableException">Windows refused a step; the message names it.</exception>
    internal static Entry Create(DesktopNotification n, Action<string, string> activated)
    {
        nint xml = 0, io = 0, doc = 0, factory = 0, toast = 0, handler = 0;
        var entry = new Entry { Id = n.Id, DefaultAction = n.DefaultAction, Activated = activated };
        try
        {
            xml = Activate("Windows.Data.Xml.Dom.XmlDocument");
            io = QueryInterface(xml, s_xmlDocumentIO);
            using (var content = new Hstring(BuildXml(n)))
            {
                Check(((delegate* unmanaged[Stdcall]<nint, nint, int>)(*(nint**)io)[LoadXmlSlot])(io, content.Value), "load the toast content");
            }

            doc = QueryInterface(xml, s_xmlDocument);
            factory = Factory("Windows.UI.Notifications.ToastNotification", s_toastFactory);
            Check(((delegate* unmanaged[Stdcall]<nint, nint, nint*, int>)(*(nint**)factory)[CreateToastSlot])(factory, doc, &toast), "create the toast");

            handler = ToastHandler.Create(entry);
            long token;
            Check(((delegate* unmanaged[Stdcall]<nint, nint, long*, int>)(*(nint**)toast)[AddActivatedSlot])(toast, handler, &token), "listen for the toast's activation");
            entry.Token = token;
            entry.Toast = toast;
            toast = 0; // the entry owns it now
            return entry;
        }
        finally
        {
            ReleaseAll(toast, factory, doc, io, xml, handler);
        }
    }

    /// <summary>Takes the toast off the screen and the action center.</summary>
    public static void Hide(Entry entry)
    {
        nint statics = 0, notifier = 0;
        try
        {
            if (entry.Toast != 0)
            {
                statics = Factory("Windows.UI.Notifications.ToastNotificationManager", s_managerStatics);
                if (((delegate* unmanaged[Stdcall]<nint, nint*, int>)(*(nint**)statics)[CreateToastNotifierSlot])(statics, &notifier) >= 0 && notifier != 0)
                {
                    _ = ((delegate* unmanaged[Stdcall]<nint, nint, int>)(*(nint**)notifier)[HideSlot])(notifier, entry.Toast);
                }
            }
        }
        finally
        {
            ReleaseAll(notifier, statics);
            entry.Detach();
        }
    }

    private static nint Activate(string className)
    {
        using var name = new Hstring(className);
        Check(RoActivateInstance(name.Value, out var instance), "create " + className);
        return instance;
    }

    private static nint Factory(string className, in Guid iid)
    {
        using var name = new Hstring(className);
        Check(RoGetActivationFactory(name.Value, iid, out var factory), "reach " + className);
        return factory != 0 ? factory : throw new ShellUnavailableException("Notifications", "Windows has no " + className);
    }

    private static nint QueryInterface(nint unknown, in Guid iid)
    {
        nint result;
        var id = iid;
        Check(((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)(*(nint**)unknown)[QueryInterfaceSlot])(unknown, &id, &result), "ask for an interface of the toast content");
        return result;
    }

    private static void Check(int hr, string what)
    {
        if (hr < 0)
        {
            throw new ShellUnavailableException("Notifications", $"Windows could not {what} (HRESULT 0x{hr:X8})");
        }
    }

    private static void ReleaseAll(params nint[] objects)
    {
        foreach (var o in objects)
        {
            if (o != 0)
            {
                _ = ((delegate* unmanaged[Stdcall]<nint, uint>)(*(nint**)o)[ReleaseSlot])(o);
            }
        }
    }

    private readonly struct Hstring : IDisposable
    {
        public Hstring(string text)
        {
            _ = WindowsCreateString(text, (uint)text.Length, out var h);
            Value = h;
        }

        public nint Value { get; }

        public void Dispose() => _ = WindowsDeleteString(Value);
    }

    // ---- the Activated handler: a COM object of our own -------------------------------------------------------------------------------

    /// <summary>
    /// A <c>TypedEventHandler&lt;ToastNotification, Object&gt;</c> as a block of native memory: the vtable pointer, a reference count and a
    /// GCHandle to the <see cref="Entry"/>. It answers for IAgileObject, because Windows calls it from a thread of its own.
    /// </summary>
    private static class ToastHandler
    {
        private struct HandlerObject
        {
            public nint Vtable;
            public int References;
            public nint Entry;
        }

        private static nint s_vtable;

        public static nint Create(Entry entry)
        {
            if (s_vtable == 0)
            {
                var table = (nint*)NativeMemory.Alloc((nuint)(4 * sizeof(nint)));
                table[0] = (nint)(delegate* unmanaged[Stdcall]<HandlerObject*, Guid*, nint*, int>)&QueryInterfaceImpl;
                table[1] = (nint)(delegate* unmanaged[Stdcall]<HandlerObject*, uint>)&AddRefImpl;
                table[2] = (nint)(delegate* unmanaged[Stdcall]<HandlerObject*, uint>)&ReleaseImpl;
                table[3] = (nint)(delegate* unmanaged[Stdcall]<HandlerObject*, nint, nint, int>)&InvokeImpl;
                if (Interlocked.CompareExchange(ref s_vtable, (nint)table, 0) != 0)
                {
                    NativeMemory.Free(table);
                }
            }

            var o = (HandlerObject*)NativeMemory.AllocZeroed((nuint)sizeof(HandlerObject));
            o->Vtable = s_vtable;
            o->References = 1;
            o->Entry = GCHandle.ToIntPtr(GCHandle.Alloc(entry));
            return (nint)o;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int QueryInterfaceImpl(HandlerObject* self, Guid* iid, nint* result)
        {
            if (result is null)
            {
                return ENoInterface;
            }

            if (*iid == s_unknown || *iid == s_agile || *iid == s_activatedHandler)
            {
                _ = Interlocked.Increment(ref self->References);
                *result = (nint)self;
                return 0;
            }

            *result = 0;
            return ENoInterface;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static uint AddRefImpl(HandlerObject* self) => (uint)Interlocked.Increment(ref self->References);

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static uint ReleaseImpl(HandlerObject* self)
        {
            var left = Interlocked.Decrement(ref self->References);
            if (left == 0)
            {
                GCHandle.FromIntPtr(self->Entry).Free();
                NativeMemory.Free(self);
            }

            return (uint)left;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int InvokeImpl(HandlerObject* self, nint sender, nint args)
        {
            nint typed = 0, hs = 0;
            try
            {
                if (GCHandle.FromIntPtr(self->Entry).Target is not Entry entry || entry.Removed || args == 0)
                {
                    return 0;
                }

                var argsId = s_activatedArgs;
                if (((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)(*(nint**)args)[QueryInterfaceSlot])(args, &argsId, &typed) < 0 || typed == 0)
                {
                    return 0;
                }

                var text = "";
                if (((delegate* unmanaged[Stdcall]<nint, nint*, int>)(*(nint**)typed)[GetArgumentsSlot])(typed, &hs) >= 0 && hs != 0)
                {
                    var p = WindowsGetStringRawBuffer(hs, out var length);
                    text = new string(p, 0, (int)length);
                }

                if (TryParseArguments(text, out var id, out var action))
                {
                    entry.Activated?.Invoke(id, action);
                }
                return 0;
            }
            catch
            {
                return ENotImpl; // an exception must not cross into Windows
            }
            finally
            {
                if (hs != 0)
                {
                    _ = WindowsDeleteString(hs);
                }

                if (typed != 0)
                {
                    _ = ((delegate* unmanaged[Stdcall]<nint, uint>)(*(nint**)typed)[ReleaseSlot])(typed);
                }
            }
        }
    }
}
