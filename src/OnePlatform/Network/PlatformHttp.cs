using System.Net.Http;
using System.Threading.Tasks;

namespace OnePlatform.Network;

/// <summary>Settings for the handler <see cref="PlatformHttp.CreateHandler"/> makes.</summary>
public sealed class PlatformHttpOptions
{
    /// <summary>Whether 301, 302, 303, 307 and 308 answers with a <c>Location</c> are followed. Defaults to true.</summary>
    public bool AllowAutoRedirect { get; set; } = true;

    /// <summary>The most redirects followed for one request. Defaults to 10. Past it the last redirect answer is returned.</summary>
    public int MaxAutomaticRedirections { get; set; } = 10;

    /// <summary>
    /// How long a connection may take to open, and how long the response may stay silent between reads, on Android. Defaults to 100 seconds.
    /// <c>HttpClient.Timeout</c> still bounds a whole call.
    /// </summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(100);
}

/// <summary>
/// Secure network access that works on every system the platform layer runs on. On Android, a NativeAOT app cannot use the runtime's own
/// TLS (it needs a native library an Android app does not ship, and the process ends when it is used), so https goes through the
/// platform's <c>HttpURLConnection</c>, driven by the package's activity class: the system's certificate store, network security
/// configuration and proxy apply. Everywhere else the handler is the runtime's own <see cref="SocketsHttpHandler"/>.
/// </summary>
/// <remarks>
/// On Android, hand the handler to <c>new HttpClient(PlatformHttp.CreateHandler())</c>; a plain <c>new HttpClient()</c> ends the process
/// on the first https request. Differences from the runtime's handler there: the system decodes gzip itself and drops the
/// <c>Content-Encoding</c> and <c>Content-Length</c> headers when it does; <c>PATCH</c> and other methods <c>HttpURLConnection</c> refuses
/// fail with <see cref="HttpRequestException"/>; the HTTP version reported is 1.1; there is no cookie jar; the request headers
/// <c>Host</c>, <c>Connection</c>, <c>Content-Length</c> and <c>Transfer-Encoding</c> are set by the system.
/// </remarks>
public static class PlatformHttp
{
    /// <summary>
    /// True when <see cref="CreateHandler"/> serves https here: always off Android; on Android when the app runs on the package's
    /// activity class built with the secure HTTP hooks. Safe on any thread.
    /// </summary>
    public static bool IsAvailable => !RunningOn.Android || AndroidActivityHost.Current is { HasHttp: true };

    /// <summary>
    /// Makes a message handler for <see cref="HttpClient"/>. The handler may be shared by many clients and used from any thread.
    /// </summary>
    /// <param name="options">Redirect and timeout settings, or null for the defaults.</param>
    /// <exception cref="MobileCapabilityException">On Android, the app's activity lacks the hooks (use the package's <c>OnePlatformActivity.dex</c>).</exception>
    public static HttpMessageHandler CreateHandler(PlatformHttpOptions? options = null)
    {
        options ??= new PlatformHttpOptions();
        if (options.MaxAutomaticRedirections < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "MaxAutomaticRedirections cannot be negative.");
        }

        if (options.Timeout <= TimeSpan.Zero || options.Timeout.TotalMilliseconds > int.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "Timeout must be positive and fit in a 32-bit count of milliseconds.");
        }

        if (!RunningOn.Android)
        {
            return new SocketsHttpHandler
            {
                AllowAutoRedirect = options.AllowAutoRedirect,
                MaxAutomaticRedirections = Math.Max(1, options.MaxAutomaticRedirections),
                ConnectTimeout = options.Timeout,
            };
        }

        if (AndroidActivityHost.Current is not { HasHttp: true } host)
        {
            throw new MobileCapabilityException("Secure HTTP", "the activity class " + MobileHosting.AndroidActivityClass + " from this version of the package (build/android/OnePlatformActivity.dex), running");
        }

        return new AndroidHttpHandler(host, options.AllowAutoRedirect, options.MaxAutomaticRedirections, (int)options.Timeout.TotalMilliseconds);
    }
}
