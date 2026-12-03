using System.Runtime.InteropServices;
using System.Threading.Tasks;
using OnePlatform.DBus;

namespace OnePlatform.Shell;

/// <summary>Hands a web address to the desktop's default handler: the OpenURI portal on Linux, <c>ShellExecuteW</c> on Windows, <c>NSWorkspace</c> on macOS.</summary>
internal static partial class OpenUrlShell
{
    private const string Service = "OpenURI";
    private const string PortalIface = "org.freedesktop.portal.OpenURI";

    /// <summary>
    /// Asks the XDG Desktop Portal to open <paramref name="url"/> (portal OpenURI.OpenURI). Returns once the portal has accepted the request;
    /// it does not wait for the handler to start.
    /// </summary>
    /// <param name="url">The address.</param>
    /// <param name="busAddress">A bus to use instead of the session bus (tests).</param>
    /// <exception cref="ShellUnavailableException">There is no session bus or no OpenURI portal.</exception>
    public static void OpenWithPortal(string url, string? busAddress = null)
    {
        DBusConnection? connection = null;
        try
        {
            connection = busAddress is null ? DBusConnection.ConnectSession() : DBusConnection.Connect(busAddress);
            var token = "op" + Guid.NewGuid().ToString("N");
            Task.Run(async () =>
            {
                await Portal.RequireAsync(connection, PortalIface).ConfigureAwait(false);
                await connection.CallAsync(Portal.Service, Portal.Path, PortalIface, "OpenURI",
                    Portal.Str(""), Portal.Str(url),
                    DBusValue.FromOptions(new KeyValuePair<string, DBusValue>[] { new("handle_token", Portal.Str(token)) })).ConfigureAwait(false);
            }).GetAwaiter().GetResult();
        }
        catch (DBusServiceUnavailableException e)
        {
            throw new ShellUnavailableException(Service, "the XDG Desktop Portal's org.freedesktop.portal.OpenURI interface (install xdg-desktop-portal and a backend for the desktop): " + e.Message);
        }
        catch (DBusException e)
        {
            throw new ShellUnavailableException(Service, "a session bus with the XDG Desktop Portal (" + e.Message + ")");
        }
        finally
        {
            connection?.Dispose();
        }
    }

    /// <summary>Opens <paramref name="url"/> with the user's default handler for its scheme (<c>ShellExecuteW</c> with the <c>open</c> verb).</summary>
    /// <exception cref="ShellUnavailableException">Windows reported that nothing could open the address.</exception>
    public static void OpenWithShellExecute(string url)
    {
        var result = ShellExecute(0, "open", url, null, null, 1);
        if (result <= 32)
        {
            throw new ShellUnavailableException(Service, "a default handler for the address (ShellExecute returned " + result + ")");
        }
    }

    [LibraryImport("shell32.dll", EntryPoint = "ShellExecuteW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint ShellExecute(nint window, string verb, string file, string? parameters, string? directory, int show);
}
