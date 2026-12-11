using System.Globalization;
using System.Linq;

namespace OnePlatform.Shell;

/// <summary>
/// One item as the Android activity describes it: address, display name, size, MIME type, whether it is a folder and, after a pick that
/// asked for a lasting grant, how that went (<c>p</c> kept, <c>c</c> the system's cap was reached, <c>u</c> the provider offers none).
/// </summary>
internal readonly record struct PickerRecord(string Uri, string Name, long? Length, string? MimeType, bool IsFolder, char Grant = '\0');

/// <summary>
/// Reads the activity's picker answer. The text comes from another process's provider (a name or type is whatever a document app chose), so
/// it is bounded and malformed records are dropped rather than trusted: records are separated by U+001E, fields by U+001F.
/// </summary>
internal static class PickerRecords
{
    internal const int MaxRecords = 20000;
    internal const int MaxNameLength = 255;

    /// <summary>The picker's reply as text: empty is a cancel, <c>!reason</c> a failure, else records (a leading <c>+</c> is allowed, as the folder listing sends one).</summary>
    /// <exception cref="ShellUnavailableException">The reply is a failure.</exception>
    public static List<PickerRecord> Parse(string reply)
    {
        var result = new List<PickerRecord>();
        if (reply.Length == 0)
        {
            return result;
        }

        if (reply[0] == '!')
        {
            throw new ShellUnavailableException("File picker", reply[1..]);
        }

        var body = reply[0] == '+' ? reply.AsSpan(1) : reply.AsSpan();
        foreach (var range in body.Split('\u001e'))
        {
            if (result.Count >= MaxRecords)
            {
                break;
            }

            var record = body[range];
            var fields = new List<string>(5);
            foreach (var f in record.Split('\u001f'))
            {
                fields.Add(record[f].ToString());
            }

            if (fields.Count is not (5 or 6) || fields[0].Length == 0 || fields[0].Length > 8192)
            {
                continue;
            }

            long? length = long.TryParse(fields[2], NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : null;
            result.Add(new PickerRecord(fields[0], CleanName(fields[1], fields[0]), length, fields[3].Length == 0 ? null : fields[3], fields[4] == "1", fields.Count == 6 && fields[5].Length == 1 ? fields[5][0] : '\0'));
        }

        return result;
    }

    /// <summary>A display name safe to show and to join to a path: no separators or control characters, at most 255 characters, never empty.</summary>
    public static string CleanName(string name, string fallbackUri)
    {
        var clean = new string(name.Select(c => c is '/' or '\\' || char.IsControl(c) ? '_' : c).ToArray()).Trim();
        if (clean.Length == 0)
        {
            var last = fallbackUri.TrimEnd('/');
            last = last[(last.LastIndexOf('/') + 1)..];
            clean = new string(Uri.UnescapeDataString(last).Select(c => c is '/' or '\\' || char.IsControl(c) ? '_' : c).ToArray()).Trim();
        }

        if (clean.Length == 0)
        {
            clean = "file";
        }

        return clean.Length > MaxNameLength ? clean[..MaxNameLength] : clean;
    }
}
