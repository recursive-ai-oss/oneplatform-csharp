using System.Linq;

namespace OnePlatform.Cocoa;

/// <summary>
/// The system pasteboard as the clipboard sees it. Kept apart from the backend so it can be used (and tested against a named pasteboard)
/// without an application object.
/// </summary>
internal static unsafe class CocoaPasteboard
{
    // NSPasteboardTypeString's value; the constant itself lives in AppKit.
    private static nint TextType => ObjC.NSString("public.utf8-plain-text");

    // The pasteboard the clipboard uses: the general one, or a named one when ONEPLATFORM_PASTEBOARD is set so a test run leaves the
    // user's clipboard alone.
    private static nint Pasteboard()
    {
        var klass = ObjC.Class("NSPasteboard");
        return Environment.GetEnvironmentVariable("ONEPLATFORM_PASTEBOARD") is { Length: > 0 } name
            ? Msg.Obj(klass, ObjC.Sel("pasteboardWithName:"), ObjC.NSString(name))
            : ObjC.Send(klass, "generalPasteboard");
    }

    private const string FileUrlType = "public.file-url", HtmlType = "public.html", TiffType = "public.tiff";

    // NSBitmapImageFileTypePNG.
    private const nuint BitmapFileTypePng = 4;

    // PNG bytes (an NSData, autoreleased) made from the pasteboard's TIFF image: the type Preview, screenshots to clipboard and older
    // programs put there instead of PNG.
    private static nint TiffAsPng(nint board)
    {
        var tiff = Msg.Obj(board, ObjC.Sel("dataForType:"), ObjC.NSString(TiffType));
        if (tiff == 0)
        {
            return 0;
        }

        var rep = Msg.Obj(ObjC.Class("NSBitmapImageRep"), ObjC.Sel("imageRepWithData:"), tiff);
        return rep == 0 ? 0 : Msg.Obj(rep, ObjC.Sel("representationUsingType:properties:"), BitmapFileTypePng, (nint)0);
    }

    // The same image as TIFF, which is the one image type every AppKit program accepts.
    private static nint PngAsTiff(nint pngData)
    {
        var rep = Msg.Obj(ObjC.Class("NSBitmapImageRep"), ObjC.Sel("imageRepWithData:"), pngData);
        return rep == 0 ? 0 : Msg.Obj(rep, ObjC.Sel("TIFFRepresentation"));
    }

    // Pasteboard types are uniform type identifiers. A media type goes through UTType, which maps known ones to their identifier and gives
    // the rest a stable dynamic one, so a custom format written here is the same type for every program that names it by media type.
    private static string TypeFor(string mime)
    {
        if (mime.Equals(ClipboardFormats.Html, StringComparison.OrdinalIgnoreCase))
        {
            return HtmlType;
        }

        var utType = ObjC.Class("UTType");
        if (utType != 0 && Msg.Obj(utType, ObjC.Sel("typeWithMIMEType:"), ObjC.NSString(mime.ToLowerInvariant())) is var type and not 0
            && Msg.Obj(type, ObjC.Sel("identifier")) is var id and not 0)
        {
            return ObjC.ToManaged(id);
        }

        return mime.ToLowerInvariant();
    }

    public static string? GetText()
    {
        using var pool = new Pool();
        var s = Msg.Obj(Pasteboard(), ObjC.Sel("stringForType:"), TextType);
        if (s == 0)
        {
            return null;
        }

        // NSUTF8StringEncoding is 4. The size is checked before the text is copied into managed memory.
        var bytes = Msg.UL(s, ObjC.Sel("lengthOfBytesUsingEncoding:"), (nuint)4);
        return bytes > PlatformClipboard.MaxTextBytes ? null : ObjC.ToManaged(s);
    }

    // The file URLs of the pasteboard's items, in order.
    private static List<string> FileUrls(nint board)
    {
        var urls = new List<string>();
        var items = ObjC.Send(board, "pasteboardItems");
        var count = items == 0 ? 0 : (int)Math.Min(Msg.UL(items, ObjC.Sel("count")), (nuint)ClipboardFormats.MaxFiles);
        for (var i = 0; i < count; i++)
        {
            var item = Msg.Obj(items, ObjC.Sel("objectAtIndex:"), (nuint)i);
            var url = Msg.Obj(item, ObjC.Sel("stringForType:"), ObjC.NSString(FileUrlType));
            if (url != 0)
            {
                urls.Add(ObjC.ToManaged(url));
            }
        }

        return urls;
    }

    public static bool Has(string mime)
    {
        using var pool = new Pool();
        var board = Pasteboard();
        if (mime.Equals(ClipboardFormats.UriList, StringComparison.OrdinalIgnoreCase))
        {
            return FileUrls(board).Count > 0;
        }

        var type = mime.Equals(ClipboardFormats.Text, StringComparison.OrdinalIgnoreCase) ? TextType : ObjC.NSString(TypeFor(mime));
        var wanted = mime.Equals(ClipboardFormats.Png, StringComparison.OrdinalIgnoreCase) ? ObjC.NSArray([type, ObjC.NSString(TiffType)]) : ObjC.NSArray([type]);
        return Msg.Obj(board, ObjC.Sel("availableTypeFromArray:"), wanted) != 0;
    }

    public static byte[]? GetData(string mime)
    {
        if (mime.Equals(ClipboardFormats.Text, StringComparison.OrdinalIgnoreCase))
        {
            return GetText() is { } t ? System.Text.Encoding.UTF8.GetBytes(t) : null;
        }

        using var pool = new Pool();
        var board = Pasteboard();
        if (mime.Equals(ClipboardFormats.UriList, StringComparison.OrdinalIgnoreCase))
        {
            var urls = FileUrls(board);
            return urls.Count == 0 ? null : System.Text.Encoding.UTF8.GetBytes(string.Concat(urls.Select(static u => u + "\r\n")));
        }

        var data = Msg.Obj(board, ObjC.Sel("dataForType:"), ObjC.NSString(TypeFor(mime)));
        if (data == 0 && mime.Equals(ClipboardFormats.Png, StringComparison.OrdinalIgnoreCase))
        {
            data = TiffAsPng(board);
        }

        if (data == 0)
        {
            return null;
        }

        // The length is checked before the bytes are copied into managed memory.
        var length = Msg.UL(data, ObjC.Sel("length"));
        if (length > (nuint)PlatformClipboard.MaxDataBytes)
        {
            return null;
        }

        var bytes = new byte[(int)length];
        if (length > 0)
        {
            new ReadOnlySpan<byte>((void*)Msg.Obj(data, ObjC.Sel("bytes")), bytes.Length).CopyTo(bytes);
        }

        return bytes;
    }

    private static nint NewItem() => ObjC.Send(ObjC.Send(ObjC.Class("NSPasteboardItem"), "alloc"), "init");

    public static bool SetText(string text) =>
        SetFormats([new ClipboardFormat(ClipboardFormats.Text, System.Text.Encoding.UTF8.GetBytes(text))]);

    public static bool SetFormats(IReadOnlyList<ClipboardFormat> formats)
    {
        using var pool = new Pool();
        // One pasteboard item holds the text, HTML and custom formats; each file is an item of its own, as Finder writes them.
        var items = new List<nint>();
        var main = NewItem();
        var mainUsed = false;
        foreach (var f in formats)
        {
            if (f.Mime.Equals(ClipboardFormats.UriList, StringComparison.OrdinalIgnoreCase))
            {
                foreach (var path in DragUri.ParseList(f.Data).Files)
                {
                    var item = items.Count == 0 && !mainUsed ? main : NewItem();
                    var url = Msg.Obj(ObjC.NSUrl(path), ObjC.Sel("absoluteString"));
                    Msg.Flag(item, ObjC.Sel("setString:forType:"), url, ObjC.NSString(FileUrlType));
                    if (item != main)
                    {
                        items.Add(item);
                    }
                    else
                    {
                        mainUsed = true;
                    }
                }

                continue;
            }

            mainUsed = true;
            if (f.Mime.Equals(ClipboardFormats.Text, StringComparison.OrdinalIgnoreCase) || f.Mime.Equals(ClipboardFormats.Html, StringComparison.OrdinalIgnoreCase))
            {
                var type = f.Mime.Equals(ClipboardFormats.Text, StringComparison.OrdinalIgnoreCase) ? TextType : ObjC.NSString(HtmlType);
                Msg.Flag(main, ObjC.Sel("setString:forType:"), ObjC.NSString(System.Text.Encoding.UTF8.GetString(f.Data)), type);
            }
            else
            {
                fixed (byte* p = f.Data)
                {
                    var ns = Msg.Obj(ObjC.Class("NSData"), ObjC.Sel("dataWithBytes:length:"), (nint)p, (nuint)f.Data.Length);
                    Msg.Flag(main, ObjC.Sel("setData:forType:"), ns, ObjC.NSString(TypeFor(f.Mime)));
                    if (f.Mime.Equals(ClipboardFormats.Png, StringComparison.OrdinalIgnoreCase) && PngAsTiff(ns) is var tiff and not 0)
                    {
                        Msg.Flag(main, ObjC.Sel("setData:forType:"), tiff, ObjC.NSString(TiffType));
                    }
                }
            }
        }

        // The text item goes first; the file items follow it, one per file.
        if (mainUsed && !items.Contains(main))
        {
            items.Insert(0, main);
        }

        var board = Pasteboard();
        Msg.UL(board, ObjC.Sel("clearContents"));
        var ok = items.Count > 0 && Msg.Flag(board, ObjC.Sel("writeObjects:"), ObjC.NSArray(items)) != 0;
        foreach (var item in items.Append(main).Distinct())
        {
            ObjC.objc_release(item);
        }

        return ok;
    }

}
