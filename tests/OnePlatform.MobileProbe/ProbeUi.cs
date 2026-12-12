using System.Threading.Tasks;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using OnePlatform.Accessibility;

namespace OnePlatform.MobileProbe;

/// <summary>What the probe shows and does: a status panel, a text field with soft keyboard buttons, and the last events, drawn on the CPU.</summary>
internal sealed class ProbeUi : IAccessibilityProvider
{
    private const uint Background = 0xFF111827;
    private const uint Panel = 0xFF1F2937;
    private const uint Accent = 0xFF38BDF8;
    private const uint Text = 0xFFE5E7EB;
    private const uint Dim = 0xFF9CA3AF;
    private const uint Good = 0xFF4ADE80;

    private static readonly uint[] FingerColors = [0xFFF87171, 0xFFFBBF24, 0xFF34D399, 0xFF60A5FA, 0xFFC084FC];

    private readonly PlatformApp _app;
    private readonly Window _window;
    private readonly List<string> _log = [];
    private readonly Dictionary<int, (float X, float Y, PointerKind Kind, float Pressure)> _touches = [];
    private readonly StringBuilder _typed = new();
    private readonly List<(int X, int Y, int W, int H, Action Click)> _buttons = [];
    private (int X, int Y, int W, int H) _field;

    // A sign-in form for the autofill checks: a user name and a password. Taps on them focus them and describe them to the system.
    private readonly StringBuilder _user = new();
    private readonly StringBuilder _pass = new();
    private (int X, int Y, int W, int H) _userRect, _passRect;
    private int _formFocus;
    private string _lastForm = "";
    private readonly List<(string Label, int X, int Y, int W, int H, Action Click)> _items = [];
    private string _status = "";
    private (int X, int Y, int W, int H) _statusRect;
    private readonly StringBuilder _layout = new();
    private string _lastLayout = "";
    private byte[] _pixels = [];
    private string _preedit = "";
    private string _lifecycle = "RESUMED";
    private string _clipboard = "-";
    private string _note = "";
    private string _fieldKind = "TEXT";
    private bool _barsHidden;
    private SystemBarStyle _style;
    private readonly Dictionary<string, Action> _byLabel = new();
    private int _enters;
    private int _backs;
    private int _frames;
    private int _taps;
    private int _surfaces;

    public ProbeUi(PlatformApp app, Window window)
    {
        _app = app;
        _window = window;
        window.TextEditMenuChosen += c => Console.WriteLine($"probe: textmenu chosen {c.Action} {c.CustomId}");
        window.TextEditMenuDismissed += () => Console.WriteLine("probe: textmenu dismissed");
    }

    private readonly Dictionary<int, long> _downAt = [];

    /// <summary>Presses a button by its label, as a tap on it would (for scripted runs on a simulator that cannot tap).</summary>
    public bool Press(string label)
    {
        if (label is "USER" or "PASS")
        {
            FocusForm(label == "USER" ? 1 : 2);
            return true;
        }

        if (!_byLabel.TryGetValue(label, out var click))
        {
            return false;
        }

        click();
        return true;
    }

    public int Backs => _backs;

    /// <summary>The last picture drawn, as 4 bytes per pixel in blue, green, red, unused order.</summary>
    public byte[] Pixels => _pixels;

    public int Frames => _frames;

    /// <summary>Takes one event: logs it and returns whether the picture changes.</summary>
    public bool Handle(in PlatformEvent e)
    {
        var inv = CultureInfo.InvariantCulture;
        switch (e.Kind)
        {
            case PlatformEventKind.TouchDown or PlatformEventKind.TouchMove:
                _touches[e.TouchId] = (e.X, e.Y, e.PointerType, e.Pressure);
                if (e.Kind == PlatformEventKind.TouchDown)
                {
                    _downAt[e.TouchId] = e.TimestampMs;
                }

                Say(inv, $"{e.Kind} id={e.TouchId} {e.PointerType} primary={e.IsPrimary} x={e.X:0} y={e.Y:0} p={e.Pressure:0.00}", e.Kind == PlatformEventKind.TouchMove);
                return true;
            case PlatformEventKind.TouchUp or PlatformEventKind.TouchCancel:
                _touches.Remove(e.TouchId);
                if (_downAt.Remove(e.TouchId, out var downAt))
                {
                    var held = e.TimestampMs - downAt;
                    Console.WriteLine($"probe: press held {held} ms, long press at {PlatformInput.LongPressTimeout.TotalMilliseconds:0} ms: {held >= PlatformInput.LongPressTimeout.TotalMilliseconds}");
                }

                Say(inv, $"{e.Kind} id={e.TouchId} {e.PointerType} primary={e.IsPrimary} x={e.X:0} y={e.Y:0}");
                if (e.Kind == PlatformEventKind.TouchUp && e.IsPrimary)
                {
                    Tap((int)e.X, (int)e.Y);
                }

                return true;
            case PlatformEventKind.PointerMoved or PlatformEventKind.PointerButtonDown or PlatformEventKind.PointerButtonUp:
                Say(inv, $"{e.Kind} {e.PointerType} primary={e.IsPrimary} x={e.X:0} y={e.Y:0}", e.Kind == PlatformEventKind.PointerMoved);
                return false;
            case PlatformEventKind.KeyDown or PlatformEventKind.KeyUp:
                Say(inv, $"{e.Kind} {e.Key}");
                if (e.Kind == PlatformEventKind.KeyDown)
                {
                    if (e.Key == Key.Backspace && Target.Length > 0)
                    {
                        Target.Length--;
                    }
                    else if (e.Key == Key.Enter)
                    {
                        _enters++;
                        if (_formFocus != 0)
                        {
                            // Sign in: the form is finished, so the system may offer to save it.
                            Console.WriteLine("probe: autofill complete");
                            _window.CompleteAutofill();
                        }
                    }
                }

                return e.Kind == PlatformEventKind.KeyDown;
            case PlatformEventKind.TextInput:
                Say(inv, $"TextInput \"{(_formFocus == 2 ? new string('*', e.Text?.Length ?? 0) : e.Text)}\"");
                Target.Append(e.Text);
                _preedit = "";
                return true;
            case PlatformEventKind.TextComposition:
                Say(inv, $"TextComposition \"{e.Text}\" cursor={e.CursorStart}..{e.CursorEnd}");
                _preedit = e.Text ?? "";
                return true;
            case PlatformEventKind.AutofillFill:
                // The system filled a field: set it as typed text and report what arrived (never the password itself).
                var filled = e.FieldId == FormUserId ? _user : e.FieldId == FormPassId ? _pass : null;
                Say(inv, $"AutofillFill field={e.FieldId} chars={e.Text?.Length ?? 0} known={filled is not null}");
                if (filled is not null)
                {
                    filled.Clear().Append(e.Text);
                }

                return true;
            case PlatformEventKind.AppLifecycle:
                _lifecycle = e.Lifecycle.ToString().ToUpperInvariant();
                Say(inv, $"AppLifecycle {e.Lifecycle}");
                return true;
            case PlatformEventKind.UrlOpened:
                Say(inv, $"UrlOpened {e.Text}");
                HandleLink(e.Text ?? "");
                return true;
            case PlatformEventKind.DocumentOpened:
                using (var document = e.Document!)
                {
                    var head = "unreadable";
                    try
                    {
                        using var reader = new System.IO.StreamReader(document.OpenRead());
                        var text = reader.ReadToEnd();
                        head = (text.Length > 40 ? text[..40] : text).Replace('\n', ' ').Trim();
                    }
                    catch (System.IO.IOException ex)
                    {
                        head = "unreadable " + ex.GetType().Name;
                    }

                    var picked = document.Picked;
                    Say(inv, $"DocumentOpened name={document.Name} uri={document.Uri} mime={picked?.MimeType ?? "-"} length={picked?.Length?.ToString(inv) ?? "-"} persistent={picked?.PersistentAddress is not null} persistProblem={picked?.PersistProblem?.ToString() ?? "-"} head={head}");
                }

                return true;
            case PlatformEventKind.SurfaceLost:
                Say(inv, "SurfaceLost");
                return false;
            case PlatformEventKind.SurfaceCreated:
                _surfaces++;
                Say(inv, $"SurfaceCreated #{_surfaces}");
                return true;
            case PlatformEventKind.WindowResized:
                Say(inv, $"WindowResized {e.Width}x{e.Height}");
                return true;
            case PlatformEventKind.WindowScaleChanged:
                Say(inv, $"WindowScaleChanged {e.Scale:0.###}");
                return true;
            case PlatformEventKind.WindowFocusChanged:
                Say(inv, $"WindowFocusChanged {e.Focused}");
                return true;
            case PlatformEventKind.SafeAreaChanged:
                Say(inv, $"SafeAreaChanged l={e.Insets.Left} t={e.Insets.Top} r={e.Insets.Right} b={e.Insets.Bottom}");
                return true;
            case PlatformEventKind.KeyboardChanged:
                Say(inv, $"KeyboardChanged height={e.Height} visible={_window.KeyboardVisible}");
                return true;
            case PlatformEventKind.OrientationChanged:
                Say(inv, $"OrientationChanged {e.Orientation}");
                return true;
            case PlatformEventKind.BackRequested:
                _backs++;
                Say(inv, $"BackRequested #{_backs}");
                return true;
            case PlatformEventKind.PointerWheel:
                Say(inv, $"PointerWheel dx={e.DeltaX:0.##} dy={e.DeltaY:0.##}");
                return false;
            default:
                Say(inv, e.Kind.ToString());
                return false;
        }
    }

    // oneplatformprobe:status/<kind> reads a permission, oneplatformprobe:permission/<kind> asks for it; the answer is printed when it comes.
    private void HandleLink(string link)
    {
        const string Status = "oneplatformprobe:status/", Ask = "oneplatformprobe:permission/";
        var ask = link.StartsWith(Ask, StringComparison.Ordinal);
        if ((ask || link.StartsWith(Status, StringComparison.Ordinal))
            && Enum.TryParse<PermissionKind>(link[(ask ? Ask : Status).Length..], true, out var kind))
        {
            var task = ask ? _app.RequestPermissionAsync(kind) : _app.GetPermissionStatusAsync(kind);
            _ = task.ContinueWith(t => Console.WriteLine($"probe: permission {(ask ? "request" : "status")} {kind} {(t.IsCompletedSuccessfully ? t.Result : t.Exception?.GetBaseException().Message)}"), TaskScheduler.Default);
        }
    }

    private void Say(IFormatProvider provider, string line, bool quiet = false)
    {
        _ = provider;
        Console.WriteLine("probe: " + line);
        if (quiet)
        {
            return;
        }

        _log.Add(line);
        if (_log.Count > 40)
        {
            _log.RemoveAt(0);
        }
    }

    private void Tap(int x, int y)
    {
        _taps++;
        foreach (var b in _buttons)
        {
            if (x >= b.X && x < b.X + b.W && y >= b.Y && y < b.Y + b.H)
            {
                b.Click();
                return;
            }
        }

        if (x >= _userRect.X && x < _userRect.X + _userRect.W && y >= _userRect.Y && y < _userRect.Y + _userRect.H)
        {
            FocusForm(1);
        }
        else if (x >= _passRect.X && x < _passRect.X + _passRect.W && y >= _passRect.Y && y < _passRect.Y + _passRect.H)
        {
            FocusForm(2);
        }
        else if (x >= _field.X && x < _field.X + _field.W && y >= _field.Y && y < _field.Y + _field.H)
        {
            Focus(_fieldKind);
        }
    }

    private const int FormUserId = 101, FormPassId = 102;

    private StringBuilder Target => _formFocus == 1 ? _user : _formFocus == 2 ? _pass : _typed;

    private void FocusForm(int which)
    {
        _formFocus = which;
        var rect = which == 1 ? _userRect : _passRect;
        var options = which == 1
            ? new TextInputOptions { Keyboard = KeyboardType.Email, ReturnKey = ReturnKey.Next, Autofill = AutofillHint.Username }
            : new TextInputOptions { Keyboard = KeyboardType.Password, ReturnKey = ReturnKey.Go, Autofill = AutofillHint.CurrentPassword };
        Try(which == 1 ? "keyboard USER" : "keyboard PASS", () => _window.SetTextInput(true, options, rect.X, rect.Y, 2, rect.H));
        SyncAutofill();
        var c = _window.Autofill;
        Console.WriteLine($"probe: autofill support={c.Support} username={c.Supports(AutofillHint.Username)} password={c.Supports(AutofillHint.CurrentPassword)} otp={c.Supports(AutofillHint.OneTimeCode)} fields={_window.AutofillFields.Count} focused={_window.AutofillFocusedId}");
    }

    // Tells the system what the form looks like now (when it changed).
    private void SyncAutofill()
    {
        var fields = new[]
        {
            new AutofillField { Id = FormUserId, Hint = AutofillHint.Username, Label = "User name", Value = _user.ToString(), Bounds = new(_userRect.X, _userRect.Y, _userRect.W, _userRect.H) },
            new AutofillField { Id = FormPassId, Hint = AutofillHint.CurrentPassword, Label = "Password", IsSecret = true, Value = _pass.ToString(), Bounds = new(_passRect.X, _passRect.Y, _passRect.W, _passRect.H) },
        };
        var focused = _formFocus == 1 ? FormUserId : _formFocus == 2 ? FormPassId : 0;
        var signature = string.Create(CultureInfo.InvariantCulture, $"{focused}|{_user}|{_pass}|{_userRect}|{_passRect}");
        if (signature != _lastForm)
        {
            _lastForm = signature;
            _window.SetAutofillFields(fields, focused);
        }
    }

    private void Focus(string kind)
    {
        _formFocus = 0;
        _fieldKind = kind;
        var options = kind switch
        {
            "EMAIL" => new TextInputOptions { Keyboard = KeyboardType.Email, ReturnKey = ReturnKey.Next },
            "NUMBER" => new TextInputOptions { Keyboard = KeyboardType.Number, ReturnKey = ReturnKey.Done },
            "PASSWORD" => new TextInputOptions { Keyboard = KeyboardType.Password, ReturnKey = ReturnKey.Go },
            "URL" => new TextInputOptions { Keyboard = KeyboardType.Url, ReturnKey = ReturnKey.Search },
            "AUTO" => new TextInputOptions { Autocorrect = true },
            _ => new TextInputOptions(),
        };
        Try("keyboard " + kind, () => _window.SetTextInput(true, options, _field.X, _field.Y, 2, _field.H));
    }

    private void Try(string what, Action action)
    {
        try
        {
            action();
            _note = what + " OK";
            Console.WriteLine("probe: " + _note);
        }
        catch (Exception ex) when (ex is PlatformException or ArgumentException)
        {
            _note = what + " " + ex.GetType().Name;
            Console.WriteLine("probe: " + what + " failed: " + ex.Message);
        }
    }

    // ---- drawing ----

    public void Draw()
    {
        var w = _window.Width;
        var h = _window.Height;
        if (w <= 0 || h <= 0)
        {
            return;
        }

        if (_pixels.Length != w * h * 4)
        {
            _pixels = new byte[w * h * 4];
        }

        var px = MemoryMarshal.Cast<byte, uint>(_pixels.AsSpan());
        px.Fill(Background);
        var u = Math.Max(1f, _window.Scale);
        var k = Math.Max(2, (int)Math.Round(u * 1.4));
        var line = 9 * k;
        var safe = _window.SafeArea;
        var margin = (int)(12 * u);
        var left = safe.Left + margin;
        var width = w - safe.Left - safe.Right - (2 * margin);
        _buttons.Clear();
        _items.Clear();
        _layout.Clear();

        // Status at the top.
        var y = safe.Top + margin;
        Rect(px, w, h, safe.Left, y - margin / 2, w - safe.Left - safe.Right, line + margin, Panel);
        DrawText(px, w, h, left, y, "ONEPLATFORM PROBE " + _app.Backend.ToString().ToUpperInvariant(), k, Accent);
        y += line + margin;
        var inv = CultureInfo.InvariantCulture;
        string[] info =
        [
            string.Create(inv, $"WINDOW {_window.Width}X{_window.Height} SCALE {_window.Scale:0.###} DPI {_window.DensityDpi:0}"),
            string.Create(inv, $"SAFE L{safe.Left} T{safe.Top} R{safe.Right} B{safe.Bottom}"),
            string.Create(inv, $"KEYBOARD {_window.KeyboardHeight} VISIBLE {_window.KeyboardVisible}"),
            string.Create(inv, $"ORIENT {_window.Orientation} LIFE {_lifecycle}"),
            string.Create(inv, $"FRAMES {_frames} TAPS {_taps} FINGERS {_touches.Count} BACKS {_backs}"),
            string.Create(inv, $"CLIP {_clipboard}   NOTE {_note}"),
        ];
        _status = info[4];
        _statusRect = (left, y, width, line);
        foreach (var text in info)
        {
            DrawText(px, w, h, left, y, text, k, Text);
            y += line;
        }

        // The sign-in form.
        y += k * 2;
        var fh2 = (int)(48 * u);
        _userRect = (left, y, width, fh2);
        _passRect = (left, y + fh2 + (margin / 2), width, fh2);
        foreach (var (rect, label, text, secret, id) in new[] { (_userRect, "USER", _user.ToString(), false, 1), (_passRect, "PASS", _pass.ToString(), true, 2) })
        {
            Rect(px, w, h, rect.X, rect.Y, rect.W, rect.H, Panel);
            Rect(px, w, h, rect.X, rect.Y + rect.H - 2, rect.W, 2, _formFocus == id && _window.TextInputActive ? Good : Dim);
            DrawText(px, w, h, rect.X + margin, rect.Y + ((rect.H - (7 * k)) / 2), label + " " + (secret ? new string('*', text.Length) : text), k, Text);
        }

        _layout.Append(string.Create(CultureInfo.InvariantCulture, $" USER={_userRect.X + (_userRect.W / 2)},{_userRect.Y + (_userRect.H / 2)} PASS={_passRect.X + (_passRect.W / 2)},{_passRect.Y + (_passRect.H / 2)}"));
        y = _passRect.Y + _passRect.H + margin;
        SyncAutofill();

        // The events, newest at the bottom of the middle area.
        y += k * 2;
        var bottomGroupHeight = (int)((40 * u * 3) + (56 * u) + (4 * margin));
        var anchor = h - safe.Bottom - bottomGroupHeight;
        var reveal = WindowInsets.ScrollToReveal(anchor + bottomGroupHeight, h, _window.KeyboardHeight, margin);
        anchor -= reveal;
        var rows = Math.Max(0, (anchor - y - margin) / line);
        var first = Math.Max(0, _log.Count - rows);
        for (var i = first; i < _log.Count; i++)
        {
            DrawText(px, w, h, left, y, _log[i], Math.Max(1, k * 3 / 4), Dim);
            y += line * 3 / 4 + 1;
        }

        // Buttons and the field are anchored to the bottom and move up with the keyboard.
        var by = anchor;
        var bh = (int)(40 * u);
        Row(px, w, h, left, by, width, bh, k, [("TEXT", () => Focus("TEXT")), ("EMAIL", () => Focus("EMAIL")), ("NUMBER", () => Focus("NUMBER")), ("PASSWORD", () => Focus("PASSWORD"))]);
        by += bh + margin;
        Row(px, w, h, left, by, width, bh, k,
        [
            ("HIDE", () => Try("hide", () => _window.SetTextInput(false))),
            ("COPY", () => Try("copy", () => _clipboard = _app.Clipboard.SetText("oneplatform probe") ? "SET" : "REFUSED")),
            ("PASTE", () => Try("paste", () =>
            {
                _clipboard = _app.Clipboard.GetText() ?? "EMPTY";
                Console.WriteLine("probe: clipboard=" + _clipboard);
            })),
            ("URL", () => Try("open url", () => _app.OpenUrl("https://example.com/"))),
            ("SHARE", () => Try("share", () => _app.Share(new ShareRequest("oneplatform probe", "probe")))),
        ]);
        by += bh + margin;
        Row(px, w, h, left, by, width, bh, k,
        [
            ("AUTO", () => Focus("AUTO")),
            ("MENU", () => Try("text menu", () =>
            {
                var menu = new TextEditMenu(TextEditActions.Cut | TextEditActions.Copy | TextEditActions.Paste | TextEditActions.SelectAll | TextEditActions.Share | TextEditActions.LookUp, [new TextEditMenuItem(100, "Probe")]);
                Console.WriteLine($"probe: text menu supported={_window.IsTextEditMenuSupported}");
                _window.ShowTextEditMenu(menu, new ScreenRect(_field.X, _field.Y, _field.W, _field.H));
            })),
            ("STYLE", () => Try("style", () =>
            {
                _style = _style == SystemBarStyle.DarkContent ? SystemBarStyle.LightContent : SystemBarStyle.DarkContent;
                _window.SetSystemBarStyle(_style);
            })),
            ("BARS", () => Try("bars", () =>
            {
                _barsHidden = !_barsHidden;
                _window.SetSystemBars(_barsHidden ? SystemBars.Hidden : SystemBars.Visible);
            })),
        ]);
        by += bh + margin;
        var fh = (int)(56 * u);
        _field = (left, by, width, fh);
        _layout.Append(string.Create(CultureInfo.InvariantCulture, $" FIELD={left + (width / 2)},{by + (fh / 2)}"));
        Rect(px, w, h, left, by, width, fh, Panel);
        Rect(px, w, h, left, by + fh - 2, width, 2, _window.TextInputActive ? Good : Dim);
        var shown = _typed.ToString();
        var fx = left + margin;
        DrawText(px, w, h, fx, by + ((fh - (7 * k)) / 2), shown, k, Text);
        if (_preedit.Length > 0)
        {
            var px0 = fx + (shown.Length * 6 * k);
            DrawText(px, w, h, px0, by + ((fh - (7 * k)) / 2), _preedit, k, Accent);
            Rect(px, w, h, px0, by + ((fh + (7 * k)) / 2) + 2, _preedit.Length * 6 * k, 2, Accent);
        }
        else if (shown.Length == 0)
        {
            DrawText(px, w, h, fx, by + ((fh - (7 * k)) / 2), "TAP HERE: " + _fieldKind + (_enters > 0 ? " RETURN " + _enters.ToString(inv) : ""), k, Dim);
        }

        // Fingers on top, one colour each, with a ring so a pen or a second finger is easy to see.
        foreach (var (id, t) in _touches)
        {
            var r = (int)((t.Kind == PointerKind.Pen ? 18 : 28) * u * (0.6f + (0.8f * t.Pressure)));
            var colour = FingerColors[id % FingerColors.Length];
            Rect(px, w, h, (int)t.X - r, (int)t.Y - 2, 2 * r, 4, colour);
            Rect(px, w, h, (int)t.X - 2, (int)t.Y - r, 4, 2 * r, colour);
            Rect(px, w, h, (int)t.X - (r / 2), (int)t.Y - (r / 2), r, r, colour);
        }

        // A frame around the safe area so an inset is visible in a capture.
        Rect(px, w, h, safe.Left, safe.Top, w - safe.Left - safe.Right, 2, Good);
        Rect(px, w, h, safe.Left, h - safe.Bottom - 2, w - safe.Left - safe.Right, 2, Good);

        // Where the controls are, so a driver outside the app can tap them (logged only when they move).
        if (_layout.ToString() is var layout && layout != _lastLayout)
        {
            _lastLayout = layout;
            Console.WriteLine("probe: layout" + layout);
        }

        _frames++;
        if (_window.CanPresentPixels)
        {
            _window.PresentPixels(_pixels, w, h);
        }

        Console.WriteLine(string.Create(inv, $"probe: frame {_frames} {w}x{h}"));
    }

    private void Row(Span<uint> px, int w, int h, int x, int y, int width, int height, int k, (string Label, Action Click)[] items)
    {
        var gap = Math.Max(4, height / 8);
        var each = (width - (gap * (items.Length - 1))) / items.Length;
        for (var i = 0; i < items.Length; i++)
        {
            var bx = x + (i * (each + gap));
            Rect(px, w, h, bx, y, each, height, Panel);
            Rect(px, w, h, bx, y, each, 2, Accent);
            var tw = items[i].Label.Length * 6 * k;
            DrawText(px, w, h, bx + Math.Max(2, (each - tw) / 2), y + ((height - (7 * k)) / 2), items[i].Label, Math.Min(k, Math.Max(1, each / (items[i].Label.Length * 6 + 1))), Text);
            _buttons.Add((bx, y, each, height, items[i].Click));
            _byLabel[items[i].Label] = items[i].Click;
            _items.Add((items[i].Label, bx, y, each, height, items[i].Click));
            _layout.Append(string.Create(CultureInfo.InvariantCulture, $" {items[i].Label}={bx + (each / 2)},{y + (height / 2)}"));
        }
    }

    private static void Rect(Span<uint> px, int w, int h, int x, int y, int rw, int rh, uint colour)
    {
        var x0 = Math.Max(0, x);
        var y0 = Math.Max(0, y);
        var x1 = Math.Min(w, x + rw);
        var y1 = Math.Min(h, y + rh);
        for (var yy = y0; yy < y1; yy++)
        {
            px.Slice((yy * w) + x0, Math.Max(0, x1 - x0)).Fill(colour);
        }
    }

    private static void DrawText(Span<uint> px, int w, int h, int x, int y, string text, int k, uint colour)
    {
        var cx = x;
        foreach (var rune in text.EnumerateRunes())
        {
            var c = rune.Value > 0xFFFF ? '\uFFFF' : (char)rune.Value;
            var rows = Font5x7.Rows(c);
            for (var r = 0; r < 7; r++)
            {
                for (var col = 0; col < 5; col++)
                {
                    if ((rows[r] & (1 << (4 - col))) != 0)
                    {
                        Rect(px, w, h, cx + (col * k), y + (r * k), k, k, colour);
                    }
                }
            }

            cx += 6 * k;
            if (cx >= w)
            {
                break;
            }
        }
    }

    // ---- accessibility: the controls above as a tree a screen reader can walk ----

    private const int FieldId = 5;
    private const int StatusId = 6;
    private const int FirstButtonId = 10;

    /// <summary>Whether something outside the touch screen (a screen reader) changed what is shown; the loop draws again.</summary>
    public bool TakeChanged()
    {
        var c = _changed;
        _changed = false;
        return c;
    }

    private bool _changed;

    int IAccessibilityProvider.RootId => 1;

    int IAccessibilityProvider.FocusedId => _window.TextInputActive ? FieldId : 0;

    AccessibleNode? IAccessibilityProvider.GetNode(int id)
    {
        if (id == 1)
        {
            var kids = new List<int> { StatusId };
            kids.AddRange(Enumerable.Range(0, _items.Count).Select(i => FirstButtonId + i));
            kids.Add(FieldId);
            return new AccessibleNode { Id = 1, Role = AccessibleRole.Document, Name = "Probe", Bounds = new(0, 0, _window.Width, _window.Height), Children = kids };
        }

        if (id == StatusId)
        {
            return new AccessibleNode { Id = id, ParentId = 1, Role = AccessibleRole.StaticText, Name = _status, Bounds = new(_statusRect.X, _statusRect.Y, _statusRect.W, _statusRect.H) };
        }

        if (id == FieldId)
        {
            var focused = _window.TextInputActive;
            return new AccessibleNode
            {
                Id = id, ParentId = 1, Role = AccessibleRole.TextField, Name = "Field", Text = _typed.ToString(), Bounds = new(_field.X, _field.Y, _field.W, _field.H),
                Actions = AccessibleActions.Focus | AccessibleActions.SetValue, States = AccessibleStates.Focusable | (focused ? AccessibleStates.Focused : 0),
                SelectionStart = _typed.Length, SelectionEnd = _typed.Length,
            };
        }

        var i = id - FirstButtonId;
        if (i < 0 || i >= _items.Count)
        {
            return null;
        }

        var b = _items[i];
        return new AccessibleNode { Id = id, ParentId = 1, Role = AccessibleRole.Button, Name = b.Label, Bounds = new(b.X, b.Y, b.W, b.H), Actions = AccessibleActions.Press, States = AccessibleStates.Focusable };
    }

    int IAccessibilityProvider.HitTest(float x, float y) => 0;

    bool IAccessibilityProvider.Perform(int id, AccessibleAction action, in AccessibleActionArgs args)
    {
        _changed = true;
        Console.WriteLine($"probe: accessibility {action} on {id}");
        if (id == FieldId && action == AccessibleAction.Focus)
        {
            Focus(_fieldKind);
            return true;
        }

        if (id == FieldId && action == AccessibleAction.SetValue)
        {
            _typed.Clear();
            _typed.Append(args.Text);
            return true;
        }

        var i = id - FirstButtonId;
        if (action == AccessibleAction.Press && i >= 0 && i < _items.Count)
        {
            _items[i].Click();
            return true;
        }

        return false;
    }
}
