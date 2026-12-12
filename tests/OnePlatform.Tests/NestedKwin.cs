using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace OnePlatform.Tests;

/// <summary>
/// A nested KWin the tests may use for real windowing: decorations, layer-shell, popups, grabs. It is a compositor the test run owns,
/// started with its own bus and runtime directory; set ONEPLATFORM_TEST_KWIN to its socket path. Optional: ONEPLATFORM_TEST_KWIN_DATA, the
/// compositor's XDG_DATA_HOME (the test program is declared there as allowed to inject input), and ONEPLATFORM_TEST_KWIN_CAPTURE, a
/// program that writes the compositor's output to the PNG path it is given. Tests skip when the socket is not set. Every class that uses it is in the
/// "nested compositor" collection, so they run one after another: they share one compositor, one pointer and one keyboard, and windows or pointer
/// positions left by a class running beside them break the others.
/// </summary>
public sealed class NestedKwinFixture : IDisposable
{
    public NestedKwinFixture()
    {
        Socket = Environment.GetEnvironmentVariable("ONEPLATFORM_TEST_KWIN");
        if (string.IsNullOrEmpty(Socket) || !File.Exists(Socket))
        {
            Socket = null;
            return;
        }

        if (Environment.GetEnvironmentVariable("ONEPLATFORM_TEST_KWIN_DATA") is { Length: > 0 } data)
        {
            // KWin hands the fake-input interface only to programs whose desktop entry asks for it.
            var dir = Path.Combine(data, "applications");
            Directory.CreateDirectory(dir);
            File.WriteAllText(
                Path.Combine(dir, "oneplatform-tests.desktop"),
                $"[Desktop Entry]\nType=Application\nName=OnePlatform tests\nExec={Environment.ProcessPath}\nX-KDE-Wayland-Interfaces=org_kde_kwin_fake_input\nNoDisplay=true\n");
        }

        try
        {
            Input = new KwinInput(Socket);
        }
        catch (PlatformException)
        {
            Input = null;
        }
    }

    /// <summary>The compositor's socket path, or null when no nested compositor is configured.</summary>
    public string? Socket { get; }

    /// <summary>Real pointer and keyboard input into the compositor; null when it would not hand out fake input.</summary>
    public KwinInput? Input { get; }

    public PlatformApp Connect(bool serverDecorations = true) => PlatformApp.Create(new PlatformOptions
    {
        Backend = PlatformBackendKind.Wayland,
        DisplayName = Socket,
        EnableGamepadDevices = false,
        UseServerDecorations = serverDecorations,
    });

    /// <summary>Writes the compositor's whole output to a PNG, when a capture program is configured.</summary>
    public static void Capture(string name)
    {
        var program = Environment.GetEnvironmentVariable("ONEPLATFORM_TEST_KWIN_CAPTURE");
        var dir = Environment.GetEnvironmentVariable("ONEPLATFORM_TEST_CAPTURE_DIR");
        if (string.IsNullOrEmpty(program) || string.IsNullOrEmpty(dir))
        {
            return;
        }

        Directory.CreateDirectory(dir);
        using var p = Process.Start(new ProcessStartInfo(program, $"\"{Path.Combine(dir, name)}.png\"") { UseShellExecute = false })!;
        p.WaitForExit(20000);
    }

    public void Dispose() => Input?.Dispose();
}

/// <summary>Pointer and key input into a nested KWin through its fake-input protocol: the compositor treats it as a real device.</summary>
public sealed unsafe class KwinInput : IDisposable
{
    private const int Authenticate = 0, PointerMotion = 1, Button = 2, Axis = 3, PointerMotionAbsolute = 9, KeyboardKey = 10, TouchDown = 4, TouchMotion = 5, TouchUp = 6, TouchFrame = 8;
    private static readonly WlInterfaceInfo s_info = Describe();

    private readonly nint _display;
    private readonly WlObject _registry;
    private WlObject? _fake;

    public KwinInput(string socketPath)
    {
        WlInterfaces.Register(s_info);
        var bytes = Encoding.UTF8.GetBytes(socketPath + "\0");
        fixed (byte* p = bytes)
        {
            _display = WlClient.DisplayConnect(p);
        }

        if (_display == 0)
        {
            throw new PlatformException("Could not connect the input client to the nested compositor.");
        }

        var display = WlObject.Wrap(_display, WlDisplay.Info, listen: false);
        _registry = display.Create(WlDisplay.Request.GetRegistry, WlRegistry.Info, 1, [0]);
        _registry.Handler = (sender, opcode, a) =>
        {
            if (opcode == WlRegistry.Event.Global && a.String(1) == s_info.Name)
            {
                var version = Math.Min(a.Uint(2), 4u);
                var name = *(nint*)WlInterfaces.Get(s_info.Name);
                _fake = _registry.Create(WlRegistry.Request.Bind, s_info, version, [a.Uint(0), (ulong)name, version, 0]);
            }
        };
        Sync();
        if (_fake is null)
        {
            WlClient.DisplayDisconnect(_display);
            throw new PlatformException("The compositor did not offer org_kde_kwin_fake_input to the test program.");
        }

        Text(Authenticate, "OnePlatform tests", "drive real windows in a nested compositor");
        Sync();
    }

    private static WlInterfaceInfo Describe()
    {
        static WlMessageInfo M(string name, string signature) => new(name, signature, new string?[signature.TrimStart('0', '1', '2', '3', '4', '5', '6').Length]);
        return new WlInterfaceInfo(
            "org_kde_kwin_fake_input",
            4,
            [
                M("authenticate", "ss"), M("pointer_motion", "ff"), M("button", "uu"), M("axis", "uf"), M("touch_down", "2uff"),
                M("touch_motion", "2uff"), M("touch_up", "2u"), M("touch_cancel", "2"), M("touch_frame", "2"), M("pointer_motion_absolute", "3ff"),
                M("keyboard_key", "4uu"),
            ],
            []);
    }

    private void Text(int opcode, string a, string b)
    {
        var x = Encoding.UTF8.GetBytes(a + "\0");
        var y = Encoding.UTF8.GetBytes(b + "\0");
        fixed (byte* px = x)
        fixed (byte* py = y)
        {
            _fake!.Send(opcode, [(ulong)px, (ulong)py]);
        }
    }

    private void Sync()
    {
        if (WlClient.DisplayRoundtrip(_display) < 0)
        {
            throw new PlatformException("Lost the input connection to the nested compositor.");
        }
    }

    /// <summary>Moves the pointer to a point of the compositor's output, in its logical pixels.</summary>
    public void MoveTo(double x, double y)
    {
        _fake!.Send(PointerMotionAbsolute, [WlObject.Fixed(x), WlObject.Fixed(y)]);
        Sync();
    }

    /// <summary>Moves the pointer by a relative amount, as a mouse does; unlike an absolute move, a locked pointer reports it.</summary>
    public void MoveBy(double dx, double dy)
    {
        _fake!.Send(PointerMotion, [WlObject.Fixed(dx), WlObject.Fixed(dy)]);
        Sync();
    }

    /// <summary>Presses or releases a pointer button (0x110 is the left one).</summary>
    public void Click(uint button, bool down)
    {
        _fake!.Send(Button, [button, down ? 1UL : 0UL]);
        Sync();
    }

    /// <summary>Turns a wheel: axis 0 is vertical (positive scrolls down), 1 horizontal; the compositor reports it as the notch count, with no axis source.</summary>
    public void Wheel(uint axis, double value)
    {
        _fake!.Send(Axis, [axis, WlObject.Fixed(value)]);
        Sync();
    }

    /// <summary>Puts a finger down (<paramref name="phase"/> 0), moves it (1) or lifts it (2), at a point of the output's logical pixels.</summary>
    public void Touch(int phase, uint id, double x, double y)
    {
        switch (phase)
        {
            case 0:
                _fake!.Send(TouchDown, [id, WlObject.Fixed(x), WlObject.Fixed(y)]);
                break;
            case 1:
                _fake!.Send(TouchMotion, [id, WlObject.Fixed(x), WlObject.Fixed(y)]);
                break;
            default:
                _fake!.Send(TouchUp, [id]);
                break;
        }

        _fake!.Send(TouchFrame, []);
        Sync();
    }

    /// <summary>Presses or releases a key by its evdev code.</summary>
    public void Key(uint code, bool down)
    {
        _fake!.Send(KeyboardKey, [code, down ? 1UL : 0UL]);
        Sync();
    }

    public void Dispose() => WlClient.DisplayDisconnect(_display);
}
