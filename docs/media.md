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
| Windows | Media Foundation source reader | Media Foundation decoders, software or hardware as the system chooses | Takes a URL itself. The reader is asked for NV12 (P010 for a stream whose header states more than 8 bits) and float PCM; pictures are converted to BGRA here with the stream's own matrix and range, and the system's RGB32 conversion is only the fallback for a stream the reader cannot hand over as 4:2:0. The system inserts the resampler. The MPEG-4 source does not apply edit lists, so each stream's first sample is taken as time zero when it is within half a second of it. The system's own colour converter treats every stream as BT.601, which is why it is not used; the colour tests run on Windows like everywhere else, including 10-bit VP9 and H.265. Pictures are system-memory samples; there is no Direct3D device manager yet, so decoding is not offloaded through DXVA unless the decoder does it by itself |
| macOS, iOS | `AVAssetReader` | AVFoundation, which uses VideoToolbox | Video and sound have their own readers on one asset; seeking starts a new reader with a time range. Takes a URL itself. AV1 needs hardware with an AV1 decoder (macOS 14 or iOS 17 and later); elsewhere `CanPlayType` and `Open` say it is not supported. A virtual Mac may claim its host's AV1 decoder and be unable to use it: `CanPlayType` then says yes, and reading throws `MediaUnsupportedException`. `hev1`-tagged H.265 is refused by the system (`hvc1` plays). 10-bit H.265 is converted to BGRA by the system, with the stream's matrix. Run on macOS and on the iOS simulator, where AV1 and VP9 are `MediaUnsupportedException` (no decoder in the simulator) |
| Linux | OneMedia reads the container; OneAudio decodes AAC, MP3, Opus, Vorbis and FLAC | Vulkan Video, then VA-API: H.264, H.265, AV1 and VP9, 8-bit and (H.265, AV1, VP9) 10-bit 4:2:0 | http(s) is fetched whole to a temporary file first. See below |
| Android | `MediaExtractor` | `MediaCodec`, the device's own decoders | Reached through our JNI; takes a path or URL. Run on the API 35 emulator: H.264 (with B-pictures), H.265, VP9, AV1, AAC, MP3, Opus and PCM clips, pictures checked against test bars, seek, including a clip whose sync picture has leading pictures (open GOP). A seek asks the extractor for the sync point a second before the target, because the extractor otherwise lands on that sync picture and the decoder starting there loses the picture at the target. A thread that decodes attaches to the Java VM and is detached by a `pthread_key_create` destructor when it ends, so readers can be used on short-lived threads. The emulator's software H.265 decoder refuses Main 10 (`MediaUnsupportedException`); 10-bit AV1 and VP9 decode. Pictures are read as 8-bit from `getOutputImage` |

`MediaTrackInfo.Rotation` is the clockwise rotation (0, 90, 180, 270) in the container's track header, read from the file with OneMedia on every system (0 for a URL on Windows, macOS, iOS and Android). The pictures themselves are never turned and `Width` and `Height` are the coded size, so a player turns the picture by `Rotation` and swaps the two for 90 and 270.

Colour: the matrix and range come from the stream (H.264 and H.265 VUI, AV1 sequence header, VP9 colour space; on Android the file's own header, else `MediaFormat`'s colour standard) and fall back on BT.601 below 720 lines and BT.709 from 720, limited range.

### Linux video

H.264, H.265, AV1 and VP9 are decoded by the graphics driver's Vulkan video decode queue. The decoder parses the parameter sets and slice headers, computes picture order and manages the reference pictures (H.264 clauses 7.3, 8.2.1 and 8.2.5), and gives the driver the slice data. Pictures are read back to the CPU as NV12 (8-bit) or as 16-bit two-plane samples with the ten bits on top (10-bit) and converted to BGRA with the stream's matrix and range (BT.601 below 720 lines and BT.709 from 720 when the stream says nothing). Output order follows the container's timestamps through a reorder buffer sized from the stream's VUI, or from the level's picture buffer size.

- Device choice: discrete before integrated; `ONEPLATFORM_MEDIA_VULKAN_DEVICE` (a device index) picks one. A device must list `VK_KHR_video_queue`, `VK_KHR_video_decode_queue` and the codec's extension (`..._h264`, `..._h265`, `..._av1`, `..._vp9`) and have a decode queue.
- **Only NVIDIA's Vulkan driver is used unless you opt in.** It is the one this decoder has been run against. In testing, Mesa's driver on an AMD integrated GPU raised video-engine page faults that left the kernel's graphics driver stuck, so other vendors are skipped unless `ONEPLATFORM_MEDIA_VULKAN_ALLOW_UNVERIFIED=1` is set. Set it only on a machine you can afford to reset. With no PCI display device and no `/dev/dri/renderD*` node the probe does not start the Vulkan loader at all and answers "no hardware decode" (the decoder falls back to VA-API where it can).
- H.265: Main and Main 10 profiles, 4:2:0 pictures; the slice data is handed to the driver with 3-byte start codes, which the NVIDIA driver needs to find the slice header. AV1: 8-bit and 10-bit 4:2:0 Main profile, hidden frames and show-existing frames; film grain is parsed but not applied.
- Not supported (typed error): interlaced field pictures and slice groups (H.264), bit depths above 10, 10-bit H.264, chroma formats other than 4:2:0, AV1 superres and frame size changes, VP9 (see below). Cropping is applied.
- VP9: profiles 0 (8-bit 4:2:0) and 2 (10-bit 4:2:0), through `VK_KHR_video_decode_vp9`, which is newer than the other three, so many drivers lack it and the open then fails with `MediaUnsupportedException`. Superframes, hidden frames and frames that copy them are handled. A size change is accepted on a key frame or intra-only frame; on an inter frame it is a typed error, since it needs reference scaling. Odd picture sizes are a typed error.
- **VA-API** is used where Vulkan Video has no verified device or lacks the codec. libva and libva-drm are opened at run time; a missing library, render node or driver profile is a `MediaUnsupportedException` naming what was expected. The decoder reuses the Vulkan path's bitstream parsers to fill libva's picture, slice and quantisation buffers (H.264, H.265 Main and Main 10, VP9 profiles 0 and 2, AV1 profile 0 at 8 and 10 bits, all 4:2:0), reads the surface back as NV12 or P010 and converts it like the Vulkan path. Limits: frame pictures only (no H.264 field pictures), H.265 up to 15 reference pictures, VP9 without reference scaling, AV1 film grain parsed but not applied and no superres.
- `ONEPLATFORM_MEDIA_DECODER=vaapi` or `vulkan` forces one API (useful where a machine has an NVIDIA Vulkan device and an AMD VA-API driver). `ONEPLATFORM_MEDIA_VAAPI_DEVICE=/dev/dri/renderD129` picks the render node; without it the first node with a working driver is used. `ONEPLATFORM_MEDIA_VAAPI=0` turns libva off entirely. Run on an AMD integrated GPU's `radeonsi` driver, the bars clips decoded with exact colours and the kernel log stayed unchanged.
- Memory: the decoder allocates one picture per reference frame plus one, a bitstream buffer that grows with the largest access unit, and a CPU read-back buffer.
- `ONEPLATFORM_MEDIA_TRACE` set to any value adds the failing picture's header fields to a decode error; `ONEPLATFORM_MEDIA_TRACE_FILE` also writes a per-picture trace to that file.

The Vulkan declarations in `src/OnePlatform.Media/Linux/VulkanTypes.g.cs` and `VulkanConstants.g.cs` are generated from the Khronos registry (`vk.xml`, `video.xml`) by `tools/VulkanGen/vkgen.py`; run it again after adding a structure to its `ROOTS` list.

## Tests

Uncompressed sound (`.wav`, `.aiff`/`.aif`/`.aifc`, `.caf` with integer, float, A-law or mu-law samples) is read by `PcmFileBackend` on every OS from OneMedia's packets, not by the system decoders, so the three containers behave alike. URLs and streams of these types go to the system decoders (Linux fetches them to a file first, so they take this path too).

On Windows, an MP3 or FLAC file with sound only is also decoded this way (OneMedia and OneAudio): Media Foundation returns an MP3's encoder delay and padding as sound and lands a seek in a FLAC file late. Video files and URLs go to Media Foundation.

**MP3 files made by joining others** are read as one sound only as far as this decoding follows them (Linux, and Windows for a file with sound only). Where the sampling rate changes, reading ends after the first part like any finished sound: `TryReadAudio` returns false and nothing is thrown. A Xing or Info header in the first part states the length of that part alone, and reading ends there even at the same rate. `MediaInfo.Duration` is the header's figure when there is one and otherwise an estimate over the whole file, so it can be longer than what is read; it does not show that a sound was cut off.

`tests/OnePlatform.Media.Tests` decodes small clips generated with a test pattern (`testdata/`: H.264 with and without B-pictures, AAC, MP3, Ogg Opus, plus H.265 and AV1 files, which are decoded where the graphics driver can and otherwise exercise the unsupported path). A test whose decoder is missing is skipped with the typed reason. Set `ONEPLATFORM_MEDIA_DUMP` to a folder to write the first, middle and last picture of each clip as PNG (`ONEPLATFORM_MEDIA_DUMP_ALL` writes every picture). Run the Linux video tests with `VK_ICD_FILENAMES` pointing at the NVIDIA ICD file where other Vulkan drivers are installed. `tests/OnePlatform.Media.AotSmoke` is a NativeAOT app that decodes the files named on its command line.
