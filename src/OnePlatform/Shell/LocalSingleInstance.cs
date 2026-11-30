using System.Linq;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

using OnePlatform.DBus;

namespace OnePlatform.Shell;

/// <summary>
/// One running copy of an app per user where there is no session bus (macOS): the first launch listens on a Unix socket in a private
/// per-user folder, and a later launch sends it its arguments and exits. It has the shape of <see cref="SingleInstance"/>: <c>Acquire</c>,
/// <see cref="IsPrimary"/>, and <see cref="ActivationRequest"/>s delivered to the running copy. (When the app is started through
/// LaunchServices, macOS already keeps one copy and brings it forward; this covers launches from a terminal or another program.) The
/// transport works on any Unix, so it is also what tests of the hand-over use on Linux.
/// </summary>
[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
public sealed class LocalSingleInstance : IDisposable
{
    private const int MaxMessage = 64 * 1024;

    private readonly Socket? _listener;
    private readonly string? _path;
    private readonly Action<ActivationRequest> _onLaunch;
    private readonly CancellationTokenSource _stop = new();
    private bool _disposed;

    private LocalSingleInstance(Socket? listener, string? path, Action<ActivationRequest> onLaunch)
    {
        _listener = listener;
        _path = path;
        _onLaunch = onLaunch;
        if (listener is not null)
        {
            _ = Task.Run(AcceptAsync);
        }
    }

    /// <summary>True when this process owns the app's socket and a later launch will be handed to it; false when the launch was handed to the running copy.</summary>
    public bool IsPrimary => _listener is not null;

    /// <summary>Becomes the running copy, or hands <paramref name="arguments"/> to the one that is.</summary>
    /// <param name="appId">The app id, which names the socket.</param>
    /// <param name="arguments">This launch's arguments, sent to the running copy.</param>
    /// <param name="onLaunch">
    /// Called on a background thread for each later launch: <see cref="ActivationKind.Open"/> when an argument is a URI (<c>scheme://</c>),
    /// otherwise <see cref="ActivationKind.Activate"/>; <see cref="ActivationRequest.Arguments"/> carries all of the launch's arguments.
    /// </param>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="IOException">The per-user folder is readable by other users, or the socket could be neither bound nor reached.</exception>
    public static LocalSingleInstance Acquire(string appId, IReadOnlyList<string> arguments, Action<ActivationRequest> onLaunch)
    {
        ArgumentNullException.ThrowIfNull(appId);
        ArgumentNullException.ThrowIfNull(arguments);
        ArgumentNullException.ThrowIfNull(onLaunch);
        var folder = Path.Combine(Path.GetTempPath(), "oa-" + Environment.UserName);
        Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        if ((File.GetUnixFileMode(folder) & (UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0)
        {
            throw new IOException($"The single-instance folder '{folder}' is readable by other users; remove it and start again.");
        }

        var path = Path.Combine(folder, Name(appId) + ".sock");
        for (var attempt = 0; attempt < 3; attempt++)
        {
            if (File.Exists(path) && TrySend(path, arguments))
            {
                return new LocalSingleInstance(null, null, onLaunch);
            }

            File.Delete(path);
            var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            try
            {
                listener.Bind(new UnixDomainSocketEndPoint(path));
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                listener.Listen(8);
                return new LocalSingleInstance(listener, path, onLaunch);
            }
            catch (SocketException)
            {
                // Another launch bound it first: send to that one on the next turn.
                listener.Dispose();
            }
        }

        throw new IOException($"Could not become the running copy or reach it through '{path}'.");
    }

    // Unix socket paths are limited to about 100 bytes, so the file is named by a hash of the app id.
    private static string Name(string id) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(id)), 0, 8).ToLowerInvariant();

    private static bool TrySend(string path, IReadOnlyList<string> arguments)
    {
        try
        {
            using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified) { SendTimeout = 2000 };
            socket.Connect(new UnixDomainSocketEndPoint(path));
            using var ms = new MemoryStream();
            using (var w = new Utf8JsonWriter(ms))
            {
                w.WriteStartObject();
                w.WriteStartArray("args");
                foreach (var a in arguments)
                {
                    w.WriteStringValue(a);
                }

                w.WriteEndArray();
                w.WriteEndObject();
            }

            ms.WriteByte((byte)'\n');
            socket.Send(ms.GetBuffer().AsSpan(0, (int)ms.Length));
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    // A blocking Accept cannot be woken by closing the socket on every system, so the loop waits with a token that Dispose cancels.
    private async Task AcceptAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            Socket client;
            try
            {
                client = await _listener!.AcceptAsync(_stop.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
            {
                return;
            }
            catch (SocketException)
            {
                continue;
            }

            using (client)
            {
                try
                {
                    // Not ReceiveTimeout: macOS refuses to set it on a socket whose peer has already hung up (EINVAL), which a
                    // client that sends and exits at once always is.
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                    timeout.CancelAfter(2000);
                    var args = await ReadAsync(client, timeout.Token).ConfigureAwait(false);
                    if (args is not null)
                    {
                        var uris = args.Where(a => a.Contains("://", StringComparison.Ordinal)).ToArray();
                        _onLaunch(new ActivationRequest(uris.Length > 0 ? ActivationKind.Open : ActivationKind.Activate, uris, args, null, new Dictionary<string, DBusValue>()));
                    }
                }
                catch (Exception ex) when (ex is SocketException or JsonException or IOException or OperationCanceledException)
                {
                    // A broken or hostile client only loses its own launch.
                }
            }
        }
    }

    // One JSON line of at most MaxMessage bytes: {"args":["..."]}. Anything else is dropped.
    private static async Task<List<string>?> ReadAsync(Socket client, CancellationToken cancellation)
    {
        var buffer = new byte[MaxMessage];
        var length = 0;
        while (length < buffer.Length)
        {
            var n = await client.ReceiveAsync(buffer.AsMemory(length), SocketFlags.None, cancellation).ConfigureAwait(false);
            if (n == 0)
            {
                break;
            }

            length = checked(length + n);
            if (Array.IndexOf(buffer, (byte)'\n', 0, length) >= 0)
            {
                break;
            }
        }

        using var doc = JsonDocument.Parse(buffer.AsMemory(0, length));
        if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("args", out var list) || list.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var args = new List<string>();
        foreach (var item in list.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
            {
                return null;
            }

            args.Add(item.GetString()!);
        }

        return args;
    }

    /// <summary>Stops listening and removes the socket. Safe to call more than once.</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _stop.Cancel();
        _listener?.Dispose();
        if (_path is not null)
        {
            try
            {
                File.Delete(_path);
            }
            catch (IOException)
            {
            }
        }
    }
}
