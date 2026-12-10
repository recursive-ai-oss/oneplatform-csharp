# Video and audio decoding: `RecursiveAI.OnePlatform.Media`

Decodes the pictures and sound of a media file with the operating system's own decoders and hands them to the caller as pixels and samples. It does not draw, play sound or keep a clock: the caller decides when to read the next frame and where it goes. No codec is bundled. It is a separate package from `RecursiveAI.OnePlatform`, so apps that never play media do not take its Linux dependencies (`RecursiveAI.OneMedia`, `RecursiveAI.OneMedia.Audio`, `RecursiveAI.OneAudio`).

```csharp
using OnePlatform.Media;

if (MediaCapabilities.CanPlayType("video/mp4; codecs=\"avc1.64001f, mp4a.40.2\"") == MediaSupport.No) return;

using var reader = MediaReader.Open("clip.mp4");            // path, file: or http(s): URL
Console.WriteLine($"{reader.Info.Duration} {reader.Info.Video?.Width}x{reader.Info.Video?.Height}");
reader.Seek(TimeSpan.FromSeconds(10));
while (reader.TryReadVideoFrame(out var frame))             // premultiplied BGRA8, rows top to bottom, no padding
{
    using (frame) { Upload(frame!.Pixels.Span, frame.Width, frame.Height, frame.Time); }
}
while (reader.TryReadAudio(out var block))                  // interleaved float32
{
    using (block) { Play(block!.Samples.Span, block.SampleRate, block.Channels, block.Time); }
}
```

Video and sound are read independently, so a caller can run each on its own thread. A reader is not thread-safe (one call at a time); every read can block, so call it off the UI thread. `VideoFrame` and `AudioBlock` own pooled buffers: dispose them after copying.

`Seek(t)` makes the next video frame the one shown at `t` (the keyframe before it is decoded and the frames between are dropped) and the next sound block start at `t`.

## Errors

- `MediaUnsupportedException` (a `MediaException`): no decoder for the container, codec or platform. `Codec` and the message name what was expected, for example `Media Foundation has no decoder ... expected a Media Foundation decoder for hvc1`, or `No hardware decoder for avc1.64000C video: expected a graphics driver with Vulkan Video decode`. A missing codec is never a blank frame.
- `MediaException`: damaged or unreachable input, or a decoder failure.
- `FileNotFoundException`: a path that does not exist.

## `canPlayType`

`MediaCapabilities.CanPlayType(mimeWithCodecs)` returns `No`, `Maybe` or `Probably` as HTML's `canPlayType` does: a known container with no codecs named is `Maybe`; every named codec decodable here is `Probably`; an unknown container or a codec this system lacks is `No`. Windows asks Media Foundation for a decoder (`MFTEnumEx`); macOS and iOS use the codecs the system ships; Linux lists the managed audio codecs and the video codecs the graphics driver decodes.

## Per system

| System | Container and audio | Video | Notes |
|---|---|---|---|
| Windows | Media Foundation source reader | Media Foundation decoders, software or hardware as the system chooses | Takes a URL itself. The reader asks for RGB32 and float PCM; the system inserts the colour converter and resampler. The MPEG-4 source does not apply edit lists, so each stream's first sample is taken as time zero when it is within half a second of it. Pictures are system-memory samples; there is no Direct3D device manager yet, so decoding is not offloaded through DXVA unless the decoder does it by itself |
| macOS, iOS | `AVAssetReader` | AVFoundation, which uses VideoToolbox | Video and sound have their own readers on one asset; seeking starts a new reader with a time range. Takes a URL itself. `hev1`-tagged H.265 is refused by the system (`hvc1` plays); rotation metadata is not applied. iOS is built against the same code and has not been run |
| Linux | OneMedia reads the container; OneAudio decodes AAC, MP3, Opus, Vorbis and FLAC | Vulkan Video: H.264, H.265, AV1 and VP9, 8-bit 4:2:0 | http(s) is fetched whole to a temporary file first. See below |
| Android | `MediaExtractor` | `MediaCodec`, the device's own decoders | Reached through our JNI; takes a path or URL. Built and AOT-linked, not yet run on a device |

### Linux video

H.264, H.265, AV1 and VP9 are decoded by the graphics driver's Vulkan video decode queue. The decoder parses the parameter sets and slice headers, computes picture order and manages the reference pictures (H.264 clauses 7.3, 8.2.1 and 8.2.5), and gives the driver the slice data. Pictures are read back to the CPU as NV12 and converted to BGRA (BT.601 below 720 lines, BT.709 from 720, limited range). Output order follows the container's timestamps through a reorder buffer sized from the stream's VUI, or from the level's picture buffer size.

- Device choice: discrete before integrated; `ONEPLATFORM_MEDIA_VULKAN_DEVICE` (a device index) picks one. A device must list `VK_KHR_video_queue`, `VK_KHR_video_decode_queue` and the codec's extension (`..._h264`, `..._h265`, `..._av1`, `..._vp9`) and have a decode queue.
- **Only NVIDIA's Vulkan driver is used unless you opt in.** It is the one this decoder has been run against. In testing, Mesa's driver on an AMD integrated GPU raised video-engine page faults that left the kernel's graphics driver stuck, so other vendors are skipped unless `ONEPLATFORM_MEDIA_VULKAN_ALLOW_UNVERIFIED=1` is set. Set it only on a machine you can afford to reset.
- H.265: Main profile, 8-bit 4:2:0 pictures; the slice data is handed to the driver with 3-byte start codes, which the NVIDIA driver needs to find the slice header. AV1: 8-bit 4:2:0 Main profile, hidden frames and show-existing frames; film grain is parsed but not applied.
- Not supported (typed error): interlaced field pictures and slice groups (H.264), bit depths above 8, chroma formats other than 4:2:0, AV1 superres and frame size changes, VP9 (see below). Cropping is applied; VUI colour information is not read.
- VP9: profile 0 (8-bit 4:2:0) only, through `VK_KHR_video_decode_vp9`, which is newer than the other three, so many drivers lack it and the open then fails with `MediaUnsupportedException`. Superframes, hidden frames and frames that copy them are handled. A size change is accepted on a key frame or intra-only frame; on an inter frame it is a typed error, since it needs reference scaling. Odd picture sizes are a typed error.
- There is no VA-API path: where Vulkan Video is missing, opening a video fails with the typed error naming what was expected.
- Memory: the decoder allocates one picture per reference frame plus one, a bitstream buffer that grows with the largest access unit, and a CPU read-back buffer.
- `ONEPLATFORM_MEDIA_TRACE` set to any value adds the failing picture's header fields to a decode error; `ONEPLATFORM_MEDIA_TRACE_FILE` also writes a per-picture trace to that file.

The Vulkan declarations in `src/OnePlatform.Media/Linux/VulkanTypes.g.cs` and `VulkanConstants.g.cs` are generated from the Khronos registry (`vk.xml`, `video.xml`) by `tools/VulkanGen/vkgen.py`; run it again after adding a structure to its `ROOTS` list.

## Tests

Uncompressed sound (`.wav`, `.aiff`/`.aif`/`.aifc`, `.caf` with integer, float, A-law or mu-law samples) is read by `PcmFileBackend` on every OS from OneMedia's packets, not by the system decoders, so the three containers behave alike. URLs and streams of these types go to the system decoders (Linux fetches them to a file first, so they take this path too).

`tests/OnePlatform.Media.Tests` decodes small clips generated with a test pattern (`testdata/`: H.264 with and without B-pictures, AAC, MP3, Ogg Opus, plus H.265 and AV1 files, which are decoded where the graphics driver can and otherwise exercise the unsupported path). A test whose decoder is missing is skipped with the typed reason. Set `ONEPLATFORM_MEDIA_DUMP` to a folder to write the first, middle and last picture of each clip as PNG (`ONEPLATFORM_MEDIA_DUMP_ALL` writes every picture). Run the Linux video tests with `VK_ICD_FILENAMES` pointing at the NVIDIA ICD file where other Vulkan drivers are installed. `tests/OnePlatform.Media.AotSmoke` is a NativeAOT app that decodes the files named on its command line.
