using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OnePlatform.DBus;

namespace OnePlatform.Shell;

/// <summary>Shared request/response plumbing for XDG Desktop Portal interfaces (portal docs, "Request").</summary>
internal static class Portal
{
    public const string Service = "org.freedesktop.portal.Desktop";
    public const string Path = "/org/freedesktop/portal/desktop";
    private const string RequestInterface = "org.freedesktop.portal.Request";

    private static readonly string[] MissingErrors =
    {
        "org.freedesktop.DBus.Error.ServiceUnknown",
        "org.freedesktop.DBus.Error.NameHasNoOwner",
        "org.freedesktop.DBus.Error.UnknownObject",
        "org.freedesktop.DBus.Error.UnknownInterface",
        "org.freedesktop.DBus.Error.UnknownProperty",
        "org.freedesktop.DBus.Error.UnknownMethod",
        "org.freedesktop.DBus.Error.NotSupported",
        "org.freedesktop.DBus.Error.NoReply",
        "org.freedesktop.DBus.Error.TimedOut",
    };

    /// <summary>
    /// True for the errors that mean the service or interface is not there. A portal frontend asked for an interface it was built
    /// without answers InvalidArgs with "No such interface".
    /// </summary>
    private static bool IsMissing(DBusErrorException e) =>
        MissingErrors.Contains(e.ErrorName)
        // The bus could not start the service it was asked to activate (Spawn.ExecFailed, Spawn.ServiceNotFound, and the rest of that family).
        || e.ErrorName.StartsWith("org.freedesktop.DBus.Error.Spawn.", StringComparison.Ordinal)
        || (e.ErrorName == "org.freedesktop.DBus.Error.InvalidArgs" && e.ErrorText.Contains("No such interface", StringComparison.OrdinalIgnoreCase));

    // Bounds, kept per connection (DBusConnection.PortalProbeTimeout, 5 s, and PortalHandleTimeout, 10 s). A working frontend answers the
    // first exchange (registration, the interface's version property) in milliseconds and returns a request's handle at once, with the
    // outcome in a Response signal. One whose backend is dead stalls until the bus gives up, so past these the portal counts as not
    // available instead of making the caller wait out the bus's 25 s. The values leave room for a cold start of the frontend.

    /// <summary>How long a connection remembers an unanswered portal before it asks again.</summary>
    private const long DeadMemoryMs = 30_000;

    private static void ThrowIfRemembered(DBusConnection c, string iface)
    {
        // Per interface: a portal can have a working notification backend and a dead file-chooser one.
        if (c.PortalDead is { } dead && dead.Interface == iface && Environment.TickCount64 < c.PortalDeadUntil)
        {
            throw new DBusServiceUnavailableException(dead.Service, dead.Interface, c.PortalProbeTimeout, (TimeoutException)dead.InnerException!);
        }
    }

    private static DBusServiceUnavailableException NoAnswer(DBusConnection c, string iface, TimeSpan waited, TimeoutException e)
    {
        var ex = new DBusServiceUnavailableException(Service, iface, waited, e);
        c.PortalDead = ex;
        c.PortalDeadUntil = Environment.TickCount64 + DeadMemoryMs;
        return ex;
    }

    // The frontend only forwards these to a backend (portal backend interface org.freedesktop.impl.portal.<Name>, served by a program
    // such as xdg-desktop-portal-kde under a bus name org.freedesktop.impl.portal.desktop.<x>). With no backend installed the frontend
    // either answers with response 2 or accepts the request and never answers it, and a never-answered request looks exactly like a
    // dialog the user has not closed yet, which must never time out. So the existence of a backend is checked up front, not the clock.
    private static readonly string[] BackedInterfaces =
    {
        "org.freedesktop.portal.FileChooser",
        "org.freedesktop.portal.Screenshot",
        "org.freedesktop.portal.GlobalShortcuts",
        "org.freedesktop.portal.Print",
        "org.freedesktop.portal.Notification",
        "org.freedesktop.portal.Background",
        "org.freedesktop.portal.RemoteDesktop",
    };

    private const string BackendPrefix = "org.freedesktop.impl.portal.";

    // Services under the prefix that are not desktop backends for the interfaces above.
    private static readonly string[] NotBackends = { BackendPrefix + "PermissionStore", BackendPrefix + "Secret", BackendPrefix + "Lockdown" };

    /// <summary>
    /// Throws when the portal frontend has no backend to forward <paramref name="iface"/> to: no service named
    /// <c>org.freedesktop.impl.portal.*</c> is running or activatable on the bus (D-Bus specification: ListNames, ListActivatableNames).
    /// Does nothing for interfaces the frontend handles itself, in a sandbox (where the bus proxy shows only the names the app may talk
    /// to), or when the bus cannot be asked: the call itself then decides.
    /// </summary>
    private static async Task RequireBackendAsync(DBusConnection c, string iface)
    {
        if (Array.IndexOf(BackedInterfaces, iface) < 0 || IsSandboxed())
        {
            return;
        }

        try
        {
            foreach (var member in new[] { "ListNames", "ListActivatableNames" })
            {
                var reply = await c.CallAsync(
                    DBusMessage.MethodCall("org.freedesktop.DBus", "/org/freedesktop/DBus", "org.freedesktop.DBus", member), c.PortalProbeTimeout).ConfigureAwait(false);
                if (reply.Body.Count > 0 && reply.Body[0].Signature == "as"
                    && reply.Body[0].GetStrings().Any(n => n.StartsWith(BackendPrefix, StringComparison.Ordinal) && Array.IndexOf(NotBackends, n) < 0))
                {
                    return;
                }
            }
        }
        catch (Exception e) when (e is TimeoutException or DBusException)
        {
            return;
        }

        throw new DBusServiceUnavailableException(Service, iface, DBusServiceUnavailableException.NoBackendCause);
    }

    /// <summary>How long a portal that is busy, not dead, is waited for: a permission or file dialog can stay open for minutes.</summary>
    private static readonly TimeSpan BusyLimit = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Whether a portal backend is on the bus and answers. The frontend runs its calls one after another on one thread, so while it waits for
    /// the user to answer a backend's dialog (a permission prompt, "Allow Apps to Take Screenshots?") it answers no method call, including the
    /// <c>version</c> probe. A backend that is running answers <c>org.freedesktop.DBus.Peer.Ping</c> (D-Bus specification) from its own event
    /// loop, which a dead one cannot: a name nobody owns, or an owner that never answers. Names are read with ListNames, never activated.
    /// </summary>
    private static async Task<bool> BackendAnswersAsync(DBusConnection c, TimeSpan bound, CancellationToken ct)
    {
        try
        {
            var names = await c.CallAsync(DBusMessage.MethodCall("org.freedesktop.DBus", "/org/freedesktop/DBus", "org.freedesktop.DBus", "ListNames"), bound, ct).ConfigureAwait(false);
            if (names.Body.Count == 0 || names.Body[0].Signature != "as")
            {
                return false;
            }

            foreach (var n in names.Body[0].GetStrings())
            {
                if (!n.StartsWith(BackendPrefix, StringComparison.Ordinal) || Array.IndexOf(NotBackends, n) >= 0)
                {
                    continue;
                }

                try
                {
                    await c.CallAsync(DBusMessage.MethodCall(n, "/", "org.freedesktop.DBus.Peer", "Ping"), bound, ct).ConfigureAwait(false);
                    return true;
                }
                catch (Exception e) when (e is TimeoutException or DBusException)
                {
                }
            }
        }
        catch (Exception e) when (e is TimeoutException or DBusException)
        {
        }

        return false;
    }

    /// <summary>
    /// Sends a portal call and waits for its reply. The call is not abandoned at <paramref name="bound"/> while a backend still answers (the
    /// frontend is then busy with a dialog, see <see cref="BackendAnswersAsync"/>): it is checked every <paramref name="bound"/> and given up only
    /// when no backend answers, or after <see cref="BusyLimit"/>. A portal with no live backend thus still fails within the bound.
    /// </summary>
    /// <exception cref="TimeoutException">No reply, and no live backend to explain the silence.</exception>
    private static async Task<DBusMessage> CallBoundedAsync(DBusConnection c, DBusMessage call, TimeSpan bound, CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var reply = c.CallAsync(call, BusyLimit, stop.Token);
        var started = Environment.TickCount64;
        while (true)
        {
            var winner = await Task.WhenAny(reply, Task.Delay(bound, ct)).ConfigureAwait(false);
            if (winner == reply)
            {
                return await reply.ConfigureAwait(false);
            }

            ct.ThrowIfCancellationRequested();
            if (Environment.TickCount64 - started >= BusyLimit.TotalMilliseconds || !await BackendAnswersAsync(c, bound, ct).ConfigureAwait(false))
            {
                if (reply.IsCompleted)
                {
                    return await reply.ConfigureAwait(false);
                }

                stop.Cancel();
                try
                {
                    await reply.ConfigureAwait(false);
                }
                catch (Exception e) when (e is OperationCanceledException or TimeoutException)
                {
                }

                ct.ThrowIfCancellationRequested();
                throw new TimeoutException("No reply to " + call.Member + " within " + bound.TotalSeconds.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + " s.");
            }
        }
    }

    private static bool IsSandboxed() =>
        File.Exists("/.flatpak-info") || Environment.GetEnvironmentVariable("SNAP") is { Length: > 0 };

    private const string RegistryInterface = "org.freedesktop.host.portal.Registry";

    /// <summary>
    /// Declares <see cref="DBusConnection.PortalAppId"/> to the portal once per connection. The portal wants it before any other portal
    /// call on the connection, so every entry point here runs it first. Never throws: the outcome is on the connection.
    /// </summary>
    public static Task EnsureRegisteredAsync(DBusConnection c)
    {
        if (c.PortalAppId is null)
        {
            return Task.CompletedTask;
        }

        lock (c)
        {
            return c.PortalRegistrationTask ??= RegisterAsync(c, c.PortalAppId);
        }
    }

    private static async Task RegisterAsync(DBusConnection c, string appId)
    {
        try
        {
            if (c.PortalCreateDesktopEntry)
            {
                DesktopEntry.EnsureHidden(appId, c.PortalAppName ?? appId);
            }

            await CallBoundedAsync(c, DBusMessage.MethodCall(Service, Path, RegistryInterface, "Register",
                DBusValue.FromString(appId), DBusValue.FromOptions(Array.Empty<KeyValuePair<string, DBusValue>>())), c.PortalProbeTimeout, CancellationToken.None).ConfigureAwait(false);
            c.PortalRegistration = new(PortalRegistrationState.Registered, "");
        }
        catch (TimeoutException)
        {
            c.PortalRegistration = new(PortalRegistrationState.Unavailable,
                "the desktop portal did not answer within " + c.PortalProbeTimeout.TotalSeconds.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + " seconds");
        }
        catch (DBusErrorException e) when (MissingErrors.Contains(e.ErrorName))
        {
            c.PortalRegistration = new(PortalRegistrationState.Unavailable,
                "this desktop portal has no " + RegistryInterface + " (" + e.ErrorName + ")");
        }
        catch (DBusErrorException e)
        {
            // Already registered, or the portal treats this process as sandboxed: it identifies the app by its own means.
            c.PortalRegistration = new(PortalRegistrationState.Failed, e.Message);
        }
        catch (Exception e) when (e is DBusException or IOException or UnauthorizedAccessException)
        {
            c.PortalRegistration = new(PortalRegistrationState.Failed, e.Message);
        }
    }

    /// <summary>Turns the portal's "An app id is required" refusal into an exception that says what to do about it.</summary>
    private static Exception Explain(DBusConnection c, DBusErrorException e)
    {
        if (e.ErrorName != "org.freedesktop.portal.Error.NotAllowed" || !e.ErrorText.Contains("app id", StringComparison.OrdinalIgnoreCase))
        {
            return e;
        }

        var reg = c.PortalRegistration;
        string why = c.PortalAppId is null
            ? "no application id was declared (set DBusConnection.PortalAppId, which registers it with " + RegistryInterface + ")"
            : reg.State switch
            {
                PortalRegistrationState.Unavailable => "registering '" + c.PortalAppId + "' was not possible: " + reg.Note,
                PortalRegistrationState.Failed => "registering '" + c.PortalAppId + "' failed: " + reg.Note,
                _ => "'" + c.PortalAppId + "' was registered but the portal still needs an app id",
            };
        return new PortalAppIdRequiredException(
            "The desktop portal cannot tell which app is calling (" + e.ErrorText + "); " + why
            + ". Starting the program from its installed .desktop entry, or in a systemd scope named app-<id>.scope, also identifies it.", e);
    }

    /// <summary>The words that say what to install to get a portal interface, for <see cref="PortalUnavailableException"/>.</summary>
    private const string Provider = "Install xdg-desktop-portal with a backend for the desktop, such as xdg-desktop-portal-gtk or xdg-desktop-portal-kde";

    /// <summary>Runs a public portal feature; a missing portal or interface becomes the typed shell error instead of a raw bus exception.</summary>
    public static async Task<T> GuardAsync<T>(string feature, Func<Task<T>> body)
    {
        try
        {
            return await body().ConfigureAwait(false);
        }
        catch (DBusServiceUnavailableException e) when (e.NoAnswer)
        {
            throw new PortalUnavailableException(feature, e);
        }
        catch (DBusServiceUnavailableException e)
        {
            throw Unavailable(feature, e);
        }
    }

    /// <summary>The typed shell error for a missing service, naming the bus name and interface and what provides them.</summary>
    public static PortalUnavailableException Unavailable(string feature, DBusServiceUnavailableException e) =>
        new(feature, e.Service, e.Interface,
            ReferenceEquals(e.InnerException, DBusServiceUnavailableException.NoBackendCause)
                ? "xdg-desktop-portal is running, but no portal backend (a service named org.freedesktop.impl.portal.desktop.*) is installed to carry it out. Install one for the desktop, such as xdg-desktop-portal-gtk or xdg-desktop-portal-kde"
            : e.Service == Service ? Provider : "Run a desktop that provides it (a notification server, or a StatusNotifierWatcher tray host)", e);

    /// <summary>Whether the session bus has the portal and exports the interface. False for any failure to ask; never throws for a missing service.</summary>
    public static async Task<bool> IsAvailableAsync(DBusConnection c, string iface)
    {
        try
        {
            await RequireAsync(c, iface).ConfigureAwait(false);
            return true;
        }
        catch (DBusException)
        {
            return false;
        }
    }

    /// <summary>Confirms the portal service exports the interface (every portal interface has a <c>version</c> property).</summary>
    /// <param name="c">The connection.</param>
    /// <param name="iface">The portal interface.</param>
    /// <param name="timeout">How long to wait for the answer; null keeps the connection's default. A portal whose backend is dead does not answer at all.</param>
    /// <param name="ct">Stops the wait.</param>
    /// <exception cref="TimeoutException">No answer within <paramref name="timeout"/> and no live backend to explain the silence (a backend that answers Ping while the frontend shows its dialog extends the wait).</exception>
    public static async Task RequireAsync(DBusConnection c, string iface, TimeSpan? timeout = null, CancellationToken ct = default)
    {
        ThrowIfRemembered(c, iface);
        await EnsureRegisteredAsync(c).ConfigureAwait(false);
        var bound = timeout ?? c.PortalProbeTimeout;
        try
        {
            await CallBoundedAsync(c,
                DBusMessage.MethodCall(Service, Path, "org.freedesktop.DBus.Properties", "Get", DBusValue.FromString(iface), DBusValue.FromString("version")),
                bound, ct).ConfigureAwait(false);
        }
        catch (TimeoutException e)
        {
            throw NoAnswer(c, iface, bound, e);
        }
        catch (DBusErrorException e) when (IsMissing(e))
        {
            throw new DBusServiceUnavailableException(Service, iface, e);
        }

        await RequireBackendAsync(c, iface).ConfigureAwait(false);
    }

    /// <summary>
    /// Calls a portal method that returns a request handle and waits for its <c>Response</c> signal. The signal subscription is made
    /// first, on the handle path computed from the token, because the portal can answer before the call returns.
    /// </summary>
    /// <returns>The response code (0 success, 1 cancelled by the user) and the results.</returns>
    public static async Task<(uint Code, Dictionary<string, DBusValue> Results)> RequestAsync(
        DBusConnection c, string iface, string member, Func<string, DBusValue[]> args, CancellationToken ct,
        IReadOnlyList<Microsoft.Win32.SafeHandles.SafeFileHandle>? fds = null)
    {
        ThrowIfRemembered(c, iface);
        await EnsureRegisteredAsync(c).ConfigureAwait(false);
        await RequireBackendAsync(c, iface).ConfigureAwait(false);
        var token = "op" + Guid.NewGuid().ToString("N");
        var expected = Path + "/request/" + c.UniqueName[1..].Replace('.', '_') + "/" + token;
        var tcs = new TaskCompletionSource<(uint, Dictionary<string, DBusValue>)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var subs = new List<IDisposable>();
        string handle = expected;
        try
        {
            subs.Add(await c.SubscribeAsync(ResponseRule(expected), m => OnResponse(m, tcs)).ConfigureAwait(false));
            DBusMessage reply;
            try
            {
                var call = DBusMessage.MethodCall(Service, Path, iface, member, args(token));
                if (fds is not null)
                {
                    call.UnixFds = fds;
                }

                reply = await CallBoundedAsync(c, call, c.PortalHandleTimeout, ct).ConfigureAwait(false);
            }
            catch (TimeoutException e)
            {
                throw NoAnswer(c, iface, c.PortalHandleTimeout, e);
            }
            catch (DBusErrorException e) when (IsMissing(e))
            {
                throw new DBusServiceUnavailableException(Service, iface, e);
            }
            catch (DBusErrorException e) when (Explain(c, e) is var ex && !ReferenceEquals(ex, e))
            {
                throw ex;
            }

            if (reply.Body.Count > 0 && reply.Body[0].Signature == "o" && reply.Body[0].GetString() != expected)
            {
                // Portals older than 0.9 pick their own handle; follow it.
                handle = reply.Body[0].GetString();
                subs.Add(await c.SubscribeAsync(ResponseRule(handle), m => OnResponse(m, tcs)).ConfigureAwait(false));
            }

            using var reg = ct.Register(() =>
            {
                // Closing the request ends the dialog; the portal may not send a Response afterwards, so finish locally.
                try
                {
                    c.Send(new DBusMessage(DBusMessageType.MethodCall)
                    {
                        Destination = Service,
                        Path = handle,
                        Interface = RequestInterface,
                        Member = "Close",
                        Flags = DBusMessageOptions.NoReplyExpected,
                    });
                }
                catch (DBusException)
                {
                }

                tcs.TrySetCanceled(ct);
            });
            return await tcs.Task.ConfigureAwait(false);
        }
        finally
        {
            foreach (var s in subs)
            {
                s.Dispose();
            }
        }
    }

    public static DBusValue Str(string? s) => DBusValue.FromString(s ?? "");

    private static DBusMatchRule ResponseRule(string path) => new() { Interface = RequestInterface, Member = "Response", Path = path };

    private static void OnResponse(DBusMessage m, TaskCompletionSource<(uint, Dictionary<string, DBusValue>)> tcs)
    {
        if (m.BodySignature != "ua{sv}")
        {
            tcs.TrySetException(new DBusProtocolException("Portal Response had signature '" + m.BodySignature + "', expected 'ua{sv}'."));
            return;
        }

        tcs.TrySetResult((m.Body[0].GetUInt32(), m.Body[1].GetOptions()));
    }

    /// <summary>Reads the results of a response and turns "ended with an error" (code 2) into an exception.</summary>
    public static bool CheckResponse(string what, uint code)
    {
        if (code == 2)
        {
            throw new DBusException("The " + what + " request ended with an error (portal response 2).");
        }

        return code == 1;
    }
}
