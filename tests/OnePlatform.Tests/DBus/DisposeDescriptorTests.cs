using System.Net.Sockets;
using OnePlatform.DBus;
using Microsoft.Win32.SafeHandles;

namespace OnePlatform.Tests.DBus;

/// <summary>
/// Disposing a connection frees its descriptor number, which the next open in the process can be given. Nothing of the connection may
/// use that number afterwards. Runs alone, because it needs one particular number.
/// </summary>
[Collection(nameof(DescriptorNumbers))]
public sealed class DisposeDescriptorTests(PrivateBus bus) : IClassFixture<PrivateBus>
{
    [Fact]
    public void ASendAfterDisposeDoesNotReachTheReusedNumber()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "descriptors are passed on Linux only");
        var client = bus.ConnectWithUnixFds();
        using var file = File.OpenHandle("/dev/null");
        using var other = new OtherSocket();
        var number = client.SocketNumber;

        // Disposed with the send under way: the message is built and the next thing it does is the system call.
        client.BeforeSendMsg = () =>
        {
            client.Dispose();
            other.TakeNumber(number);
        };

        var signal = DBusMessage.Signal("/test", "org.example.Test", "Descriptor", DBusValue.FromInt32(1));
        signal.UnixFds = [file];
        var error = Record.Exception(() => client.Send(signal));

        Assert.True(other.Taken);
        Assert.Equal(0, other.Peer.Available);
        Assert.IsType<DBusException>(error);
    }

    [Fact]
    public void AReaderDoesNotReadTheReusedNumberAfterDispose()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "descriptors are passed on Linux only");
        var server = bus.Connect();
        var client = bus.ConnectWithUnixFds();
        using var other = new OtherSocket();
        var number = client.SocketNumber;
        using var disposed = new ManualResetEventSlim();

        // The handler runs on the reader thread, which goes back to reading when it returns.
        using var subscription = client.Subscribe(new DBusMatchRule { Interface = "org.example.Test", Member = "Stop" }, _ =>
        {
            client.Dispose();
            other.TakeNumber(number);
            other.Peer.Send("hello"u8);
            disposed.Set();
        });
        server.EmitSignal("/test", "org.example.Test", "Stop");

        Assert.True(disposed.Wait(10000));
        Assert.True(other.Taken);
        Thread.Sleep(500);

        // Still there for the socket that now has the number.
        Assert.Equal(5, other.Number!.Available);
    }

    /// <summary>A connected socket pair, one end of which can be moved to a chosen descriptor number.</summary>
    private sealed class OtherSocket : IDisposable
    {
        private readonly Socket _end;

        public OtherSocket()
        {
            var path = Path.Combine(Path.GetTempPath(), "op-pair-" + Guid.NewGuid().ToString("N")[..12]);
            using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            listener.Bind(new UnixDomainSocketEndPoint(path));
            listener.Listen(1);
            _end = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            _end.Connect(new UnixDomainSocketEndPoint(path));
            Peer = listener.Accept();
        }

        public Socket Peer { get; }

        public Socket? Number { get; private set; }

        public bool Taken => Number is not null;

        public void TakeNumber(int number)
        {
            var got = FakeCompositor.Fcntl((int)_end.Handle, 1030 /* F_DUPFD_CLOEXEC */, number);
            var handle = new SafeSocketHandle(got, ownsHandle: true);
            if (got != number)
            {
                handle.Dispose();
                return;
            }

            Number = new Socket(handle);
        }

        public void Dispose()
        {
            Number?.Dispose();
            _end.Dispose();
            Peer.Dispose();
        }
    }
}
