using System.Runtime.InteropServices;

namespace OnePlatform.Media.Tests;

/// <summary>
/// Apple decodes AV1 only in hardware that has it (not every Mac does, and virtual machines may not reach it), whatever the version of macOS.
/// </summary>
internal static partial class AppleAv1
{
    private const uint CodecTypeAv1 = 0x61763031; // 'av01'

    [LibraryImport("/System/Library/Frameworks/VideoToolbox.framework/VideoToolbox")]
    private static partial byte VTIsHardwareDecodeSupported(uint codecType);

    /// <summary>
    /// Skips the calling test for an AV1 clip when macOS says it has no AV1 decoder and reading the first picture indeed fails. A Mac that
    /// decodes the clip runs the test.
    /// </summary>
    public static void SkipIfThisMacCannotDecode(string path)
    {
        if (!OperatingSystem.IsMacOS() || !Path.GetFileName(path).Contains("av1", StringComparison.Ordinal) || VTIsHardwareDecodeSupported(CodecTypeAv1) != 0)
        {
            return;
        }

        try
        {
            using var reader = MediaReader.Open(path);
            if (reader.TryReadVideoFrame(out var frame))
            {
                frame!.Dispose();
            }
        }
        catch (MediaException ex)
        {
            Assert.Skip("no AV1 decoder on this Mac (VideoToolbox): " + ex.Message);
        }
    }
}
