using System.Runtime.InteropServices;

namespace OnePlatform.Media.Tests;

/// <summary>
/// Apple decodes AV1 only in hardware that has it: not every Mac does, whatever the version of macOS. A virtual machine may claim the
/// host chip's decoder and still be unable to use it.
/// </summary>
internal static partial class AppleAv1
{
    private const uint CodecTypeAv1 = 0x61763031; // 'av01'

    [LibraryImport("/System/Library/Frameworks/VideoToolbox.framework/VideoToolbox")]
    private static partial byte VTIsHardwareDecodeSupported(uint codecType);

    [LibraryImport("/usr/lib/libSystem.B.dylib", StringMarshalling = StringMarshalling.Utf8)]
    private static unsafe partial int sysctlbyname(string name, int* value, nuint* size, void* newValue, nuint newSize);

    private static unsafe bool IsVirtualMachine()
    {
        int present = 0;
        nuint size = sizeof(int);
        return sysctlbyname("kern.hv_vmm_present", &present, &size, null, 0) == 0 && present == 1;
    }

    /// <summary>
    /// Skips the calling test for an AV1 clip when reading the first picture fails and either macOS says it has no AV1 decoder or this is a
    /// virtual machine. A Mac that decodes the clip runs the test, and on a real Mac that claims the decoder a failure fails the test.
    /// </summary>
    public static void SkipIfThisMacCannotDecode(string path)
    {
        if (!OperatingSystem.IsMacOS() || !Path.GetFileName(path).Contains("av1", StringComparison.Ordinal)
            || (VTIsHardwareDecodeSupported(CodecTypeAv1) != 0 && !IsVirtualMachine()))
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
            Assert.Skip("no usable AV1 decoder on this Mac: " + ex.Message);
        }
    }
}
