namespace OnePlatform;

/// <summary>The platform-neutral decisions of the Android backend: how options become Android's constants. Kept free of JNI so they can be tested anywhere.</summary>
internal static class AndroidInputMap
{
    // android.text.InputType
    private const int ClassText = 0x1;
    private const int ClassNumber = 0x2;
    private const int ClassPhone = 0x3;
    private const int TextFlagAutoCorrect = 0x8000;
    private const int TextFlagMultiLine = 0x20000;
    private const int TextFlagNoSuggestions = 0x80000;
    private const int TextVariationUri = 0x10;
    private const int TextVariationEmail = 0x20;
    private const int TextVariationPassword = 0x80;
    private const int NumberFlagDecimal = 0x2000;

    // android.view.inputmethod.EditorInfo
    private const int ImeActionNone = 1;
    private const int ImeActionGo = 2;
    private const int ImeActionSearch = 3;
    private const int ImeActionSend = 4;
    private const int ImeActionNext = 5;
    private const int ImeActionDone = 6;

    /// <summary>The <c>InputType</c> and <c>imeOptions</c> values for a field's options.</summary>
    public static (int InputType, int ImeOptions) Map(TextInputOptions options)
    {
        var type = options.Keyboard switch
        {
            KeyboardType.Email => ClassText | TextVariationEmail,
            KeyboardType.Url => ClassText | TextVariationUri,
            KeyboardType.Password => ClassText | TextVariationPassword,
            KeyboardType.Number => ClassNumber | NumberFlagDecimal,
            KeyboardType.Phone => ClassPhone,
            _ => ClassText,
        };
        if ((type & 0xf) == ClassText)
        {
            type |= options.Autocorrect && options.Keyboard == KeyboardType.Text ? TextFlagAutoCorrect : TextFlagNoSuggestions;
            if (options.ReturnKey == ReturnKey.NewLine)
            {
                type |= TextFlagMultiLine;
            }
        }

        var ime = options.ReturnKey switch
        {
            ReturnKey.Done => ImeActionDone,
            ReturnKey.Go => ImeActionGo,
            ReturnKey.Next => ImeActionNext,
            ReturnKey.Search => ImeActionSearch,
            ReturnKey.Send => ImeActionSend,
            ReturnKey.NewLine => ImeActionNone,
            _ => 0,
        };
        return (type, ime);
    }

    /// <summary>Whether the options need the platform's own activity (an input connection) because the system's default keyboard attach cannot express them.</summary>
    public static bool NeedsInputConnection(TextInputOptions options) =>
        options.Keyboard != KeyboardType.Text || options.ReturnKey != ReturnKey.Default || options.Autocorrect;

    /// <summary>
    /// How the device is held, from <c>Display.getRotation()</c> and the window's shape. Rotation 0 is the device's natural orientation, which is
    /// portrait on a phone and landscape on most tablets, so the shape of the window decides which; each quarter turn counter-clockwise then
    /// puts the top of the portrait screen towards the left (90), downwards (180) or towards the right (270).
    /// </summary>
    public static ScreenOrientation Orientation(int rotation, int width, int height)
    {
        if (rotation is < 0 or > 3)
        {
            return ScreenOrientation.Unknown;
        }

        var portraitNow = height >= width;
        var naturalPortrait = rotation % 2 == 0 ? portraitNow : !portraitNow;
        ScreenOrientation[] phone = [ScreenOrientation.Portrait, ScreenOrientation.LandscapeLeft, ScreenOrientation.PortraitUpsideDown, ScreenOrientation.LandscapeRight];
        ScreenOrientation[] tablet = [ScreenOrientation.LandscapeRight, ScreenOrientation.Portrait, ScreenOrientation.LandscapeLeft, ScreenOrientation.PortraitUpsideDown];
        return (naturalPortrait ? phone : tablet)[rotation];
    }

    /// <summary>The pointer kind of an <c>AMotionEvent</c> tool type.</summary>
    public static PointerKind Pointer(int toolType) => toolType switch
    {
        AndroidNative.ToolTypeStylus or AndroidNative.ToolTypeEraser => PointerKind.Pen,
        AndroidNative.ToolTypeMouse => PointerKind.Mouse,
        _ => PointerKind.Touch,
    };

    /// <summary>
    /// Copies BGRX pixels into an RGBA_8888 or RGBX_8888 buffer with its own row stride, as many rows and columns as both have, and makes
    /// every pixel opaque. Returns how many pixels were copied per row.
    /// </summary>
    public static unsafe int CopyBgraToRgba(ReadOnlySpan<byte> bgra, int srcWidth, int srcHeight, byte* dst, int dstWidth, int dstHeight, int dstStridePixels) =>
        CopyBgraToRgba(bgra, srcWidth, srcHeight, dst, dstWidth, dstHeight, dstStridePixels, PixelRect.Full(srcWidth, srcHeight));

    /// <summary>The same, for only the part of the picture inside <paramref name="area"/> (clipped to what both have). Returns the pixels copied per row.</summary>
    public static unsafe int CopyBgraToRgba(ReadOnlySpan<byte> bgra, int srcWidth, int srcHeight, byte* dst, int dstWidth, int dstHeight, int dstStridePixels, PixelRect area)
    {
        var clipped = area.Clip(Math.Min(srcWidth, dstWidth), Math.Min(srcHeight, dstHeight));
        for (var y = clipped.Y; y < clipped.Bottom; y++)
        {
            var src = bgra.Slice(checked(((y * srcWidth) + clipped.X) * 4), clipped.Width * 4);
            var row = dst + checked((((long)y * dstStridePixels) + clipped.X) * 4);
            for (var x = 0; x < clipped.Width; x++)
            {
                row[x * 4] = src[x * 4 + 2];
                row[x * 4 + 1] = src[x * 4 + 1];
                row[x * 4 + 2] = src[x * 4];
                row[x * 4 + 3] = 0xff;
            }
        }

        return clipped.Width;
    }
}
