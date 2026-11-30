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
    };

    /// <summary>Confirms the portal service exports the interface (every portal interface has a <c>version</c> property).</summary>
    public static async Task RequireAsync(DBusConnection c, string iface)
    {
        try
        {
            await c.CallAsync(Service, Path, "org.freedesktop.DBus.Properties", "Get",
                DBusValue.FromString(iface), DBusValue.FromString("version")).ConfigureAwait(false);
        }
        catch (DBusErrorException e) when (MissingErrors.Contains(e.ErrorName))
        {
            throw new DBusServiceUnavailableException(Service, iface, e);
        }
    }

    /// <summary>
    /// Calls a portal method that returns a request handle and waits for its <c>Response</c> signal. The signal subscription is made
    /// first, on the handle path computed from the token, because the portal can answer before the call returns.
    /// </summary>
    /// <returns>The response code (0 success, 1 cancelled by the user) and the results.</returns>
    public static async Task<(uint Code, Dictionary<string, DBusValue> Results)> RequestAsync(
        DBusConnection c, string iface, string member, Func<string, DBusValue[]> args, CancellationToken ct)
    {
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
                reply = await c.CallAsync(Service, Path, iface, member, args(token)).ConfigureAwait(false);
            }
            catch (DBusErrorException e) when (MissingErrors.Contains(e.ErrorName))
            {
                throw new DBusServiceUnavailableException(Service, iface, e);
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

    public static DBusValue Str(string s) => DBusValue.FromString(s);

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
