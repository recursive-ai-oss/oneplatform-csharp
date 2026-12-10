using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace OnePlatform.Media.Linux;

/// <summary>A graphics device that can decode a codec with Vulkan Video (VK_KHR_video_decode_queue and the codec's extension).</summary>
internal sealed unsafe class VulkanVideoDevice
{
    public nint Physical;
    public string Name = "";
    public uint DecodeFamily;
    public uint CopyFamily;
    public uint DeviceType;
}

internal static unsafe class VulkanVideo
{
    private static readonly object s_lock = new();
    private static List<VulkanVideoDevice>? s_h264;
    private static nint s_instance;
    private static string s_reason = "no Vulkan library was found";

    public static VulkanApi? Api => VulkanApi.TryLoad();

    public static nint Instance => s_instance;

    /// <summary>Why no device was found, for the error message.</summary>
    public static string Reason => s_reason;

    /// <summary>Devices that decode H.264, best first: discrete, then integrated. <c>ONEPLATFORM_MEDIA_VULKAN_DEVICE</c> (a device index) picks one.</summary>
    public static List<VulkanVideoDevice> H264Devices()
    {
        lock (s_lock)
        {
            return s_h264 ??= Probe();
        }
    }

    private static List<VulkanVideoDevice> Probe()
    {
        var result = new List<VulkanVideoDevice>();
        var api = VulkanApi.TryLoad();
        if (api is null)
        {
            return result;
        }

        var name = Encoding.ASCII.GetBytes("OnePlatform.Media\0");
        fixed (byte* pName = name)
        {
            var app = VkApplicationInfo.Init();
            app.pApplicationName = pName;
            app.apiVersion = (1u << 22) | (3u << 12);   // Vulkan 1.3: synchronization2 is core
            var ici = VkInstanceCreateInfo.Init();
            ici.pApplicationInfo = &app;
            nint inst;
            var r = api.vkCreateInstance(&ici, null, &inst);
            if (r != 0)
            {
                s_reason = $"vkCreateInstance failed ({r})";
                return result;
            }

            api.LoadInstance(inst);
            s_instance = inst;
        }

        uint n = 0;
        api.vkEnumeratePhysicalDevices(s_instance, &n, null);
        if (n == 0)
        {
            s_reason = "the Vulkan loader lists no device";
            return result;
        }

        var devices = new nint[n];
        fixed (nint* pd = devices)
        {
            api.vkEnumeratePhysicalDevices(s_instance, &n, pd);
        }

        var wanted = Environment.GetEnvironmentVariable("ONEPLATFORM_MEDIA_VULKAN_DEVICE");
        for (var i = 0; i < n; i++)
        {
            if (wanted is not null && int.TryParse(wanted, out var w) && w != i)
            {
                continue;
            }

            if (TryDevice(api, devices[i], out var dev))
            {
                result.Add(dev);
            }
        }

        result.Sort((a, b) => Rank(a).CompareTo(Rank(b)));
        s_reason = result.Count == 0 ? "no Vulkan device has a video decode queue with H.264 decode (VK_KHR_video_decode_h264)" : "";
        return result;
    }

    private static int Rank(VulkanVideoDevice d) => d.DeviceType == 2 ? 0 : d.DeviceType == 1 ? 1 : 2;

    private static bool TryDevice(VulkanApi api, nint pd, out VulkanVideoDevice dev)
    {
        dev = new VulkanVideoDevice { Physical = pd };
        // The device must list the three extensions.
        uint ec = 0;
        api.vkEnumerateDeviceExtensionProperties(pd, null, &ec, null);
        if (ec == 0)
        {
            return false;
        }

        var raw = new byte[ec * 260];
        string[] needed = ["VK_KHR_video_queue", "VK_KHR_video_decode_queue", "VK_KHR_video_decode_h264"];
        var found = new bool[needed.Length];
        fixed (byte* p = raw)
        {
            api.vkEnumerateDeviceExtensionProperties(pd, null, &ec, p);
            for (var i = 0; i < ec; i++)
            {
                var s = Marshal.PtrToStringAnsi((nint)(p + i * 260)) ?? "";
                for (var k = 0; k < needed.Length; k++)
                {
                    found[k] |= s == needed[k];
                }
            }
        }

        if (Array.IndexOf(found, false) >= 0)
        {
            return false;
        }

        VkPhysicalDeviceProperties props;
        api.vkGetPhysicalDeviceProperties(pd, &props);
        dev.Name = Marshal.PtrToStringAnsi((nint)props.deviceName) ?? "";
        dev.DeviceType = (uint)props.deviceType;

        uint qn = 0;
        api.vkGetPhysicalDeviceQueueFamilyProperties2(pd, &qn, null);
        var q = new VkQueueFamilyProperties2[qn];
        var qv = new VkQueueFamilyVideoPropertiesKHR[qn];
        for (var i = 0; i < qn; i++)
        {
            q[i] = VkQueueFamilyProperties2.Init();
            qv[i] = VkQueueFamilyVideoPropertiesKHR.Init();
        }

        fixed (VkQueueFamilyProperties2* pq = q)
        fixed (VkQueueFamilyVideoPropertiesKHR* pv = qv)
        {
            for (var i = 0; i < qn; i++)
            {
                pq[i].pNext = &pv[i];
            }

            api.vkGetPhysicalDeviceQueueFamilyProperties2(pd, &qn, pq);
            int decode = -1, copy = -1;
            for (var i = 0; i < qn; i++)
            {
                var flags = (uint)pq[i].queueFamilyProperties.queueFlags;
                if ((flags & Vk.VK_QUEUE_VIDEO_DECODE_BIT_KHR) != 0 && ((uint)pv[i].videoCodecOperations & Vk.VK_VIDEO_CODEC_OPERATION_DECODE_H264_BIT_KHR) != 0 && decode < 0)
                {
                    decode = i;
                }
            }

            if (decode < 0)
            {
                return false;
            }

            // Copies (and the layout changes before them) go to a family that supports transfer: the decode family itself when it does.
            for (var i = 0; i < qn && copy < 0; i++)
            {
                var flags = (uint)pq[i].queueFamilyProperties.queueFlags;
                if ((flags & (Vk.VK_QUEUE_TRANSFER_BIT | Vk.VK_QUEUE_GRAPHICS_BIT | Vk.VK_QUEUE_COMPUTE_BIT)) != 0 && (i == decode || copy < 0) && ((int)(flags & Vk.VK_QUEUE_TRANSFER_BIT) != 0 && i == decode))
                {
                    copy = i;
                }
            }

            for (var i = 0; i < qn && copy < 0; i++)
            {
                var flags = (uint)pq[i].queueFamilyProperties.queueFlags;
                if ((flags & (Vk.VK_QUEUE_GRAPHICS_BIT | Vk.VK_QUEUE_COMPUTE_BIT)) != 0)
                {
                    copy = i;
                }
            }

            if (copy < 0)
            {
                return false;
            }

            dev.DecodeFamily = (uint)decode;
            dev.CopyFamily = (uint)copy;
        }

        return true;
    }
}

/// <summary>
/// Decodes H.264 with the graphics driver's Vulkan Video decode queue (Vulkan specification, "Video Decode Operations" and
/// "H.264 Decode Operations"): 8-bit 4:2:0 frame pictures. The application keeps the decoded picture buffer, so
/// <see cref="H264Dpb"/> does the picture order and reference marking and this class hands the result to the driver.
/// </summary>
internal sealed unsafe class VulkanH264Decoder : IVideoDecoder
{
    private const uint DecodeSrcUsage = 0x2000;   // VK_BUFFER_USAGE_VIDEO_DECODE_SRC_BIT_KHR

    private readonly VulkanApi _api;
    private readonly VulkanVideoDevice _dev;
    private readonly int _lengthSize;
    private readonly Dictionary<int, H264Sps> _sps = [];
    private readonly Dictionary<int, H264Pps> _pps = [];
    private readonly H264Dpb _dpb = new();
    private readonly PriorityQueue<VideoFrame, long> _reorder = new();
    private readonly string _codec;

    private nint _device, _decodeQueue, _copyQueue, _decodeCb, _copyCb;
    private ulong _decodePool, _copyPool, _decodeFence, _copyFence;
    private VkPhysicalDeviceMemoryProperties _mem;
    private bool _created;

    // Session state, rebuilt when the picture size or reference count changes.
    private ulong _session, _params;
    private bool _paramsDirty = true;
    private bool _sessionReset;
    private int _codedW, _codedH, _slots, _imgW, _imgH;
    private bool _coincide;
    private uint _format;
    private ulong[] _image = [], _view = [], _imageMem = [];
    private int[] _layout = [];        // 0 undefined, 1 decode DPB layout
    private ulong _outImage, _outView, _outMem;
    private ulong[] _sessionMem = [];
    private ulong _bitstream, _bitstreamMem;
    private long _bitstreamSize;
    private byte* _bitstreamMap;
    private ulong _readback, _readbackMem;
    private byte* _readbackMap;
    private ulong _bitAlignOffset = 1, _bitAlignSize = 1;
    private VkVideoCapabilitiesKHR _caps;
    private VkVideoProfileInfoKHR _profile;
    private VkVideoDecodeH264ProfileInfoKHR _h264Profile;
    private VkVideoProfileListInfoKHR _profileList;
    private readonly bool[] _slotBusy = new bool[17];
    private H264Sps? _activeSps;
    private long _frames;

    public VulkanH264Decoder(string codecName, ReadOnlyMemory<byte> avcC)
    {
        _codec = codecName;
        var devices = VulkanVideo.H264Devices();
        if (devices.Count == 0 || VulkanVideo.Api is not { HasVideoCommands: true } api)
        {
            throw new MediaUnsupportedException(codecName, $"No hardware decoder for {codecName} video: expected a graphics driver with Vulkan Video decode (VK_KHR_video_decode_queue and VK_KHR_video_decode_h264); {VulkanVideo.Reason}.");
        }

        _api = api;
        _dev = devices[0];
        _lengthSize = 4;
        var cfg = avcC.Span;
        if (cfg.Length >= 7 && cfg[0] == 1)
        {
            _lengthSize = (cfg[4] & 3) + 1;
            var p = 5;
            var nSps = cfg[p++] & 31;
            for (var i = 0; i < nSps && p + 2 <= cfg.Length; i++)
            {
                var len = (cfg[p] << 8) | cfg[p + 1];
                p += 2;
                if (p + len > cfg.Length)
                {
                    break;
                }

                AddParameterSet(cfg.Slice(p, len));
                p += len;
            }

            var nPps = p < cfg.Length ? cfg[p++] : 0;
            for (var i = 0; i < nPps && p + 2 <= cfg.Length; i++)
            {
                var len = (cfg[p] << 8) | cfg[p + 1];
                p += 2;
                if (p + len > cfg.Length)
                {
                    break;
                }

                AddParameterSet(cfg.Slice(p, len));
                p += len;
            }
        }
        else if (cfg.Length == 0)
        {
            _lengthSize = 0;   // Annex B: parameter sets travel in the stream
        }

        try
        {
            CreateDevice();
            if (_sps.Count > 0)
            {
                var first = _sps.Values.First();
                CheckSupported(first);
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public static bool Supported => VulkanVideo.H264Devices().Count > 0;

    public void Decode(ReadOnlySpan<byte> sample, TimeSpan pts, TimeSpan duration, List<VideoFrame> output)
    {
        var nals = H264Nal.Split(sample, _lengthSize);
        var slices = new List<(int Start, int Length)>();
        foreach (var (start, length) in nals)
        {
            var type = sample[start] & 31;
            switch (type)
            {
                case 7:
                case 8:
                    AddParameterSet(sample.Slice(start, length));
                    break;
                case 1:
                case 5:
                    slices.Add((start, length));
                    break;
            }
        }

        if (slices.Count == 0)
        {
            return;
        }

        var h = H264SliceHeader.Parse(sample.Slice(slices[0].Start, slices[0].Length), id => _pps.GetValueOrDefault(id), id => _sps.GetValueOrDefault(id));
        if (h.FieldPic)
        {
            throw new MediaUnsupportedException(_codec, "The H.264 stream has field pictures (interlaced); only frame pictures are decoded.");
        }

        if (h.RedundantPicCnt > 0)
        {
            return;
        }

        var pps = _pps[h.PpsId];
        var sps = _sps[pps.SpsId];
        CheckSupported(sps);
        EnsureSession(sps);
        if (h.IsIdr)
        {
            _dpb.Reset();
            Array.Clear(_slotBusy);
        }

        var (top, bottom) = _dpb.ComputePoc(h, sps, out var frameNumOffset);
        var slot = FreeSlot();
        VideoFrame frame;
        try
        {
            frame = DecodePicture(sample, slices, h, sps, pps, slot, top, bottom, pts, duration);
        }
        catch (MediaException ex) when (Environment.GetEnvironmentVariable("ONEPLATFORM_MEDIA_TRACE") is not null)
        {
            throw new MediaException($"{ex.Message} [picture {_frames}: frame_num {h.FrameNum}, type {h.SliceType}, idr {h.IsIdr}, ref_idc {h.NalRefIdc}, poc {top}/{bottom}, slot {slot}, refs {_dpb.Refs.Count}, slices {slices.Count}, coincide {_coincide}, {sps.CodedWidth}x{sps.CodedHeight} profile {sps.ProfileIdc} level {sps.LevelIdc} refframes {sps.MaxNumRefFrames}]", ex);
        }

        foreach (var freed in _dpb.Mark(h, sps, slot, top, bottom, frameNumOffset))
        {
            _slotBusy[freed] = false;
        }

        _slotBusy[slot] = h.NalRefIdc != 0 && _dpb.Refs.Exists(r => r.Slot == slot);
        _reorder.Enqueue(frame, pts.Ticks);
        _frames++;
        while (_reorder.Count > sps.ReorderDepth)
        {
            output.Add(_reorder.Dequeue());
        }
    }

    public void Flush(List<VideoFrame> output)
    {
        while (_reorder.Count > 0)
        {
            output.Add(_reorder.Dequeue());
        }
    }

    public void Reset()
    {
        while (_reorder.Count > 0)
        {
            _reorder.Dequeue().Dispose();
        }

        _dpb.Reset();
        Array.Clear(_slotBusy);
        _sessionReset = false;
    }

    public void Dispose()
    {
        while (_reorder.Count > 0)
        {
            _reorder.Dequeue().Dispose();
        }

        if (_created)
        {
            _api.vkDeviceWaitIdle(_device);
            DestroySession();
            if (_decodeFence != 0)
            {
                _api.vkDestroyFence(_device, _decodeFence, null);
            }

            if (_copyFence != 0)
            {
                _api.vkDestroyFence(_device, _copyFence, null);
            }

            if (_decodePool != 0)
            {
                _api.vkDestroyCommandPool(_device, _decodePool, null);
            }

            if (_copyPool != 0)
            {
                _api.vkDestroyCommandPool(_device, _copyPool, null);
            }

            _api.vkDestroyDevice(_device, null);
            _created = false;
        }
    }

    private void AddParameterSet(ReadOnlySpan<byte> nal)
    {
        if (nal.Length < 2)
        {
            return;
        }

        try
        {
            switch (nal[0] & 31)
            {
                case 7:
                {
                    var s = H264Sps.Parse(nal);
                    if (!_sps.TryGetValue(s.Id, out var old) || !old.Raw.AsSpan().SequenceEqual(s.Raw))
                    {
                        _sps[s.Id] = s;
                        _paramsDirty = true;
                    }

                    break;
                }

                case 8:
                {
                    var p = H264Pps.Parse(nal, id => _sps.GetValueOrDefault(id));
                    if (!_pps.TryGetValue(p.Id, out var old) || !old.Raw.AsSpan().SequenceEqual(p.Raw))
                    {
                        _pps[p.Id] = p;
                        _paramsDirty = true;
                    }

                    break;
                }
            }
        }
        catch (H264FormatException ex)
        {
            throw new MediaException("The H.264 parameter sets are damaged: " + ex.Message, ex);
        }
    }

    private void CheckSupported(H264Sps sps)
    {
        if (sps.ChromaFormatIdc != 1 || sps.BitDepthLuma != 8 || sps.BitDepthChroma != 8)
        {
            throw new MediaUnsupportedException(_codec, $"The H.264 stream is {sps.BitDepthLuma}-bit with chroma format {sps.ChromaFormatIdc}; only 8-bit 4:2:0 is decoded.");
        }
    }

    private static void Check(int result, string what)
    {
        if (result != 0)
        {
            throw new MediaException($"Vulkan {what} failed (VkResult {result}).");
        }
    }

    private void CreateDevice()
    {
        float prio = 1f;
        var qci = stackalloc VkDeviceQueueCreateInfo[2];
        var count = _dev.DecodeFamily == _dev.CopyFamily ? 1u : 2u;
        qci[0] = VkDeviceQueueCreateInfo.Init();
        qci[0].queueFamilyIndex = _dev.DecodeFamily;
        qci[0].queueCount = 1;
        qci[0].pQueuePriorities = &prio;
        if (count == 2)
        {
            qci[1] = VkDeviceQueueCreateInfo.Init();
            qci[1].queueFamilyIndex = _dev.CopyFamily;
            qci[1].queueCount = 1;
            qci[1].pQueuePriorities = &prio;
        }

        var f13 = VkPhysicalDeviceVulkan13Features.Init();
        f13.synchronization2 = 1;
        var exts = new[] { Vk.VK_KHR_VIDEO_QUEUE_EXTENSION_NAME, Vk.VK_KHR_VIDEO_DECODE_QUEUE_EXTENSION_NAME, Vk.VK_KHR_VIDEO_DECODE_H264_EXTENSION_NAME };
        var names = stackalloc byte*[exts.Length];
        for (var i = 0; i < exts.Length; i++)
        {
            names[i] = (byte*)Marshal.StringToCoTaskMemUTF8(exts[i]);
        }

        try
        {
            var dci = VkDeviceCreateInfo.Init();
            dci.pNext = &f13;
            dci.queueCreateInfoCount = count;
            dci.pQueueCreateInfos = qci;
            dci.enabledExtensionCount = (uint)exts.Length;
            dci.ppEnabledExtensionNames = names;
            nint dev;
            Check(_api.vkCreateDevice(_dev.Physical, &dci, null, &dev), "vkCreateDevice");
            _device = dev;
            _created = true;
        }
        finally
        {
            for (var i = 0; i < exts.Length; i++)
            {
                Marshal.FreeCoTaskMem((nint)names[i]);
            }
        }

        nint q;
        _api.vkGetDeviceQueue(_device, _dev.DecodeFamily, 0, &q);
        _decodeQueue = q;
        _api.vkGetDeviceQueue(_device, _dev.CopyFamily, 0, &q);
        _copyQueue = q;
        fixed (VkPhysicalDeviceMemoryProperties* memProps = &_mem)
        {
            _api.vkGetPhysicalDeviceMemoryProperties(_dev.Physical, memProps);
        }

        (_decodePool, _decodeCb, _decodeFence) = NewSubmitter(_dev.DecodeFamily);
        (_copyPool, _copyCb, _copyFence) = _dev.DecodeFamily == _dev.CopyFamily ? NewSubmitter(_dev.CopyFamily) : NewSubmitter(_dev.CopyFamily);
    }

    private (ulong Pool, nint Cb, ulong Fence) NewSubmitter(uint family)
    {
        var pi = VkCommandPoolCreateInfo.Init();
        pi.flags = Vk.VK_COMMAND_POOL_CREATE_RESET_COMMAND_BUFFER_BIT;
        pi.queueFamilyIndex = family;
        ulong pool;
        Check(_api.vkCreateCommandPool(_device, &pi, null, &pool), "vkCreateCommandPool");
        var ai = VkCommandBufferAllocateInfo.Init();
        ai.commandPool = pool;
        ai.level = Vk.VK_COMMAND_BUFFER_LEVEL_PRIMARY;
        ai.commandBufferCount = 1;
        nint cb;
        Check(_api.vkAllocateCommandBuffers(_device, &ai, &cb), "vkAllocateCommandBuffers");
        var fi = VkFenceCreateInfo.Init();
        ulong fence;
        Check(_api.vkCreateFence(_device, &fi, null, &fence), "vkCreateFence");
        return (pool, cb, fence);
    }

    private int FindMemory(uint typeBits, uint required, uint preferred)
    {
        var best = -1;
        for (var i = 0; i < _mem.memoryTypeCount; i++)
        {
            if ((typeBits & (1u << i)) == 0)
            {
                continue;
            }

            var flags = (uint)_mem.memoryTypes[i].propertyFlags;
            if ((flags & required) != required)
            {
                continue;
            }

            if ((flags & preferred) == preferred)
            {
                return i;
            }

            if (best < 0)
            {
                best = i;
            }
        }

        return best;
    }

    private ulong Allocate(VkMemoryRequirements req, uint required, uint preferred, string what)
    {
        var mt = FindMemory(req.memoryTypeBits, required, preferred);
        if (mt < 0)
        {
            throw new MediaException($"The device has no memory type for the {what}.");
        }

        var ai = VkMemoryAllocateInfo.Init();
        ai.allocationSize = req.size;
        ai.memoryTypeIndex = (uint)mt;
        ulong mem;
        Check(_api.vkAllocateMemory(_device, &ai, null, &mem), "vkAllocateMemory (" + what + ")");
        return mem;
    }

    private void EnsureSession(H264Sps sps)
    {
        var refs = Math.Max(sps.MaxNumRefFrames, 1);
        var slots = refs + 1;
        if (_session != 0 && (_codedW != sps.CodedWidth || _codedH != sps.CodedHeight || _slots < slots))
        {
            _api.vkDeviceWaitIdle(_device);
            DestroySession();
            _paramsDirty = true;
        }

        if (_session == 0)
        {
            CreateSession(sps, slots);
        }

        if (_paramsDirty || _params == 0)
        {
            CreateParameters();
        }

        _activeSps = sps;
    }

    private void CreateSession(H264Sps sps, int slots)
    {
        _codedW = sps.CodedWidth;
        _codedH = sps.CodedHeight;
        _slots = slots;
        _h264Profile = VkVideoDecodeH264ProfileInfoKHR.Init();
        _h264Profile.stdProfileIdc = Vk.STD_VIDEO_H264_PROFILE_IDC_HIGH;
        _h264Profile.pictureLayout = 0;   // VK_VIDEO_DECODE_H264_PICTURE_LAYOUT_PROGRESSIVE_KHR
        _profile = VkVideoProfileInfoKHR.Init();
        _profile.videoCodecOperation = (int)Vk.VK_VIDEO_CODEC_OPERATION_DECODE_H264_BIT_KHR;
        _profile.chromaSubsampling = Vk.VK_VIDEO_CHROMA_SUBSAMPLING_420_BIT_KHR;
        _profile.lumaBitDepth = Vk.VK_VIDEO_COMPONENT_BIT_DEPTH_8_BIT_KHR;
        _profile.chromaBitDepth = Vk.VK_VIDEO_COMPONENT_BIT_DEPTH_8_BIT_KHR;
        fixed (VkVideoDecodeH264ProfileInfoKHR* hp = &_h264Profile)
        fixed (VkVideoProfileInfoKHR* pp = &_profile)
        fixed (VkVideoProfileListInfoKHR* pl = &_profileList)
        fixed (VkVideoCapabilitiesKHR* pc = &_caps)
        {
            _profile.pNext = hp;
            _profileList = VkVideoProfileListInfoKHR.Init();
            _profileList.profileCount = 1;
            _profileList.pProfiles = pp;

            var h264Caps = VkVideoDecodeH264CapabilitiesKHR.Init();
            var decCaps = VkVideoDecodeCapabilitiesKHR.Init();
            decCaps.pNext = &h264Caps;
            _caps = VkVideoCapabilitiesKHR.Init();
            _caps.pNext = &decCaps;
            var cr = _api.vkGetPhysicalDeviceVideoCapabilitiesKHR(_dev.Physical, pp, pc);
            if (cr != 0)
            {
                throw new MediaUnsupportedException(_codec, $"The device {_dev.Name} cannot decode this H.264 profile (vkGetPhysicalDeviceVideoCapabilitiesKHR returned {cr}).");
            }

            _caps.pNext = null;
            _coincide = (decCaps.flags & Vk.VK_VIDEO_DECODE_CAPABILITY_DPB_AND_OUTPUT_COINCIDE_BIT_KHR) != 0;
            _bitAlignOffset = Math.Max(_caps.minBitstreamBufferOffsetAlignment, 1);
            _bitAlignSize = Math.Max(_caps.minBitstreamBufferSizeAlignment, 1);
            if (_codedW > _caps.maxCodedExtent.width || _codedH > _caps.maxCodedExtent.height)
            {
                throw new MediaUnsupportedException(_codec, $"The device {_dev.Name} decodes pictures up to {_caps.maxCodedExtent.width}x{_caps.maxCodedExtent.height}; the stream is {_codedW}x{_codedH}.");
            }

            if (slots > _caps.maxDpbSlots || slots - 1 > _caps.maxActiveReferencePictures)
            {
                throw new MediaUnsupportedException(_codec, $"The stream needs {slots - 1} reference pictures; the device {_dev.Name} keeps {_caps.maxActiveReferencePictures}.");
            }

            var gw = Math.Max(_caps.pictureAccessGranularity.width, 1);
            var gh = Math.Max(_caps.pictureAccessGranularity.height, 1);
            _imgW = (int)((((uint)_codedW + gw - 1) / gw) * gw);
            _imgH = (int)((((uint)_codedH + gh - 1) / gh) * gh);
            _format = PickFormat(pl, (uint)(_coincide ? (Vk.VK_IMAGE_USAGE_VIDEO_DECODE_DST_BIT_KHR | Vk.VK_IMAGE_USAGE_VIDEO_DECODE_DPB_BIT_KHR | Vk.VK_IMAGE_USAGE_TRANSFER_SRC_BIT) : Vk.VK_IMAGE_USAGE_VIDEO_DECODE_DPB_BIT_KHR), out var dpbTiling, out var dpbFlags);

            var si = VkVideoSessionCreateInfoKHR.Init();
            si.queueFamilyIndex = _dev.DecodeFamily;
            si.pVideoProfile = pp;
            si.pictureFormat = (int)_format;
            si.maxCodedExtent = new VkExtent2D { width = (uint)Math.Max(_codedW, (int)_caps.minCodedExtent.width), height = (uint)Math.Max(_codedH, (int)_caps.minCodedExtent.height) };
            si.referencePictureFormat = (int)_format;
            si.maxDpbSlots = (uint)slots;
            si.maxActiveReferencePictures = (uint)(slots - 1);
            fixed (VkExtensionProperties* hv = &_caps.stdHeaderVersion)
            {
                si.pStdHeaderVersion = hv;
                ulong session;
                Check(_api.vkCreateVideoSessionKHR(_device, &si, null, &session), "vkCreateVideoSessionKHR");
                _session = session;
            }

            uint mc = 0;
            _api.vkGetVideoSessionMemoryRequirementsKHR(_device, _session, &mc, null);
            var reqs = new VkVideoSessionMemoryRequirementsKHR[mc];
            for (var i = 0; i < mc; i++)
            {
                reqs[i] = VkVideoSessionMemoryRequirementsKHR.Init();
            }

            var binds = new VkBindVideoSessionMemoryInfoKHR[mc];
            _sessionMem = new ulong[mc];
            fixed (VkVideoSessionMemoryRequirementsKHR* rq = reqs)
            fixed (VkBindVideoSessionMemoryInfoKHR* bi = binds)
            {
                Check(_api.vkGetVideoSessionMemoryRequirementsKHR(_device, _session, &mc, rq), "vkGetVideoSessionMemoryRequirementsKHR");
                for (var i = 0; i < mc; i++)
                {
                    _sessionMem[i] = Allocate(rq[i].memoryRequirements, 0, Vk.VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT, "video session");
                    bi[i] = VkBindVideoSessionMemoryInfoKHR.Init();
                    bi[i].memoryBindIndex = rq[i].memoryBindIndex;
                    bi[i].memory = _sessionMem[i];
                    bi[i].memorySize = rq[i].memoryRequirements.size;
                }

                Check(_api.vkBindVideoSessionMemoryKHR(_device, _session, mc, bi), "vkBindVideoSessionMemoryKHR");
            }

            _image = new ulong[slots];
            _view = new ulong[slots];
            _imageMem = new ulong[slots];
            _layout = new int[slots];
            var usage = (uint)(_coincide ? (Vk.VK_IMAGE_USAGE_VIDEO_DECODE_DST_BIT_KHR | Vk.VK_IMAGE_USAGE_VIDEO_DECODE_DPB_BIT_KHR | Vk.VK_IMAGE_USAGE_TRANSFER_SRC_BIT) : Vk.VK_IMAGE_USAGE_VIDEO_DECODE_DPB_BIT_KHR);
            for (var i = 0; i < slots; i++)
            {
                (_image[i], _view[i], _imageMem[i]) = NewImage(pl, usage, dpbTiling, dpbFlags);
            }

            if (!_coincide)
            {
                var outFormat = PickFormat(pl, Vk.VK_IMAGE_USAGE_VIDEO_DECODE_DST_BIT_KHR | Vk.VK_IMAGE_USAGE_TRANSFER_SRC_BIT, out var outTiling, out var outFlags);
                if (outFormat != _format)
                {
                    throw new MediaUnsupportedException(_codec, "The device decodes into a different picture format than it keeps references in.");
                }

                (_outImage, _outView, _outMem) = NewImage(pl, Vk.VK_IMAGE_USAGE_VIDEO_DECODE_DST_BIT_KHR | Vk.VK_IMAGE_USAGE_TRANSFER_SRC_BIT, outTiling, outFlags);
            }

            // Read-back buffer for both planes (8-bit 4:2:0: luma, then chroma pairs).
            var rbSize = (ulong)(_codedW * _codedH * 3 / 2);
            var bi2 = VkBufferCreateInfo.Init();
            bi2.size = rbSize;
            bi2.usage = Vk.VK_BUFFER_USAGE_TRANSFER_DST_BIT;
            ulong rb;
            Check(_api.vkCreateBuffer(_device, &bi2, null, &rb), "vkCreateBuffer");
            _readback = rb;
            VkMemoryRequirements mr;
            _api.vkGetBufferMemoryRequirements(_device, rb, &mr);
            _readbackMem = Allocate(mr, Vk.VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT | Vk.VK_MEMORY_PROPERTY_HOST_COHERENT_BIT, Vk.VK_MEMORY_PROPERTY_HOST_CACHED_BIT, "read-back buffer");
            Check(_api.vkBindBufferMemory(_device, rb, _readbackMem, 0), "vkBindBufferMemory");
            void* map;
            Check(_api.vkMapMemory(_device, _readbackMem, 0, ulong.MaxValue, 0, &map), "vkMapMemory");
            _readbackMap = (byte*)map;
        }

        GrowBitstream(1 << 20);
    }

    private uint PickFormat(VkVideoProfileListInfoKHR* profileList, uint usage, out int tiling, out uint createFlags)
    {
        var fi = VkPhysicalDeviceVideoFormatInfoKHR.Init();
        fi.pNext = profileList;
        fi.imageUsage = usage;
        uint n = 0;
        _api.vkGetPhysicalDeviceVideoFormatPropertiesKHR(_dev.Physical, &fi, &n, null);
        var props = new VkVideoFormatPropertiesKHR[n];
        for (var i = 0; i < n; i++)
        {
            props[i] = VkVideoFormatPropertiesKHR.Init();
        }

        fixed (VkVideoFormatPropertiesKHR* pp = props)
        {
            Check(_api.vkGetPhysicalDeviceVideoFormatPropertiesKHR(_dev.Physical, &fi, &n, pp), "vkGetPhysicalDeviceVideoFormatPropertiesKHR");
            for (var i = 0; i < n; i++)
            {
                if (pp[i].format == Vk.VK_FORMAT_G8_B8R8_2PLANE_420_UNORM)
                {
                    tiling = pp[i].imageTiling;
                    createFlags = pp[i].imageCreateFlags;
                    return (uint)pp[i].format;
                }
            }
        }

        throw new MediaUnsupportedException(_codec, $"The device {_dev.Name} has no 8-bit 4:2:0 two-plane picture format for H.264 decode.");
    }

    private (ulong Image, ulong View, ulong Memory) NewImage(VkVideoProfileListInfoKHR* profileList, uint usage, int tiling, uint createFlags)
    {
        var ii = VkImageCreateInfo.Init();
        ii.pNext = profileList;
        ii.flags = createFlags;
        ii.imageType = Vk.VK_IMAGE_TYPE_2D;
        ii.format = (int)_format;
        ii.extent = new VkExtent3D { width = (uint)_imgW, height = (uint)_imgH, depth = 1 };
        ii.mipLevels = 1;
        ii.arrayLayers = 1;
        ii.samples = Vk.VK_SAMPLE_COUNT_1_BIT;
        ii.tiling = tiling;
        ii.usage = usage;
        var fams = stackalloc uint[2] { _dev.DecodeFamily, _dev.CopyFamily };
        if (_dev.DecodeFamily != _dev.CopyFamily)
        {
            ii.sharingMode = Vk.VK_SHARING_MODE_CONCURRENT;
            ii.queueFamilyIndexCount = 2;
            ii.pQueueFamilyIndices = fams;
        }

        ii.initialLayout = Vk.VK_IMAGE_LAYOUT_UNDEFINED;
        ulong img;
        Check(_api.vkCreateImage(_device, &ii, null, &img), "vkCreateImage");
        VkMemoryRequirements mr;
        _api.vkGetImageMemoryRequirements(_device, img, &mr);
        var mem = Allocate(mr, 0, Vk.VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT, "picture");
        Check(_api.vkBindImageMemory(_device, img, mem, 0), "vkBindImageMemory");
        var vi = VkImageViewCreateInfo.Init();
        vi.image = img;
        vi.viewType = Vk.VK_IMAGE_VIEW_TYPE_2D;
        vi.format = (int)_format;
        vi.subresourceRange = new VkImageSubresourceRange { aspectMask = Vk.VK_IMAGE_ASPECT_COLOR_BIT, levelCount = 1, layerCount = 1 };
        ulong view;
        Check(_api.vkCreateImageView(_device, &vi, null, &view), "vkCreateImageView");
        return (img, view, mem);
    }

    private void GrowBitstream(long size)
    {
        if (_bitstream != 0)
        {
            _api.vkUnmapMemory(_device, _bitstreamMem);
            _api.vkDestroyBuffer(_device, _bitstream, null);
            _api.vkFreeMemory(_device, _bitstreamMem, null);
        }

        size = (size + (long)_bitAlignSize - 1) / (long)_bitAlignSize * (long)_bitAlignSize;
        var bi = VkBufferCreateInfo.Init();
        fixed (VkVideoProfileListInfoKHR* pl = &_profileList)
        {
            bi.pNext = pl;
            bi.size = (ulong)size;
            bi.usage = DecodeSrcUsage;
            ulong buf;
            Check(_api.vkCreateBuffer(_device, &bi, null, &buf), "vkCreateBuffer");
            _bitstream = buf;
            VkMemoryRequirements mr;
            _api.vkGetBufferMemoryRequirements(_device, buf, &mr);
            _bitstreamMem = Allocate(mr, Vk.VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT | Vk.VK_MEMORY_PROPERTY_HOST_COHERENT_BIT, 0, "bitstream buffer");
            Check(_api.vkBindBufferMemory(_device, buf, _bitstreamMem, 0), "vkBindBufferMemory");
            void* map;
            Check(_api.vkMapMemory(_device, _bitstreamMem, 0, ulong.MaxValue, 0, &map), "vkMapMemory");
            _bitstreamMap = (byte*)map;
            _bitstreamSize = size;
        }
    }

    private void DestroySession()
    {
        if (_params != 0)
        {
            _api.vkDestroyVideoSessionParametersKHR(_device, _params, null);
            _params = 0;
        }

        if (_readback != 0)
        {
            _api.vkUnmapMemory(_device, _readbackMem);
            _api.vkDestroyBuffer(_device, _readback, null);
            _api.vkFreeMemory(_device, _readbackMem, null);
            _readback = 0;
        }

        if (_bitstream != 0)
        {
            _api.vkUnmapMemory(_device, _bitstreamMem);
            _api.vkDestroyBuffer(_device, _bitstream, null);
            _api.vkFreeMemory(_device, _bitstreamMem, null);
            _bitstream = 0;
        }

        for (var i = 0; i < _image.Length; i++)
        {
            _api.vkDestroyImageView(_device, _view[i], null);
            _api.vkDestroyImage(_device, _image[i], null);
            _api.vkFreeMemory(_device, _imageMem[i], null);
        }

        _image = [];
        if (_outImage != 0)
        {
            _api.vkDestroyImageView(_device, _outView, null);
            _api.vkDestroyImage(_device, _outImage, null);
            _api.vkFreeMemory(_device, _outMem, null);
            _outImage = 0;
        }

        if (_session != 0)
        {
            _api.vkDestroyVideoSessionKHR(_device, _session, null);
            _session = 0;
        }

        foreach (var m in _sessionMem)
        {
            _api.vkFreeMemory(_device, m, null);
        }

        _sessionMem = [];
        _sessionReset = false;
    }

    private static int LevelEnum(int levelIdc) => levelIdc switch
    {
        <= 10 => 0, 11 => 1, 12 => 2, 13 => 3, 20 => 4, 21 => 5, 22 => 6, 30 => 7, 31 => 8, 32 => 9,
        40 => 10, 41 => 11, 42 => 12, 50 => 13, 51 => 14, 52 => 15, 60 => 16, 61 => 17, _ => 18,
    };

    private void CreateParameters()
    {
        if (_params != 0)
        {
            _api.vkDeviceWaitIdle(_device);
            _api.vkDestroyVideoSessionParametersKHR(_device, _params, null);
            _params = 0;
        }

        var spsList = _sps.Values.ToList();
        var ppsList = _pps.Values.Where(p => _sps.ContainsKey(p.SpsId)).ToList();
        var sps = new StdVideoH264SequenceParameterSet[spsList.Count];
        var spsLists = new StdVideoH264ScalingLists[spsList.Count];
        var offsets = new nint[spsList.Count];
        var pps = new StdVideoH264PictureParameterSet[ppsList.Count];
        var ppsLists = new StdVideoH264ScalingLists[ppsList.Count];
        try
        {
            fixed (StdVideoH264ScalingLists* psl = spsLists)
            fixed (StdVideoH264ScalingLists* ppl = ppsLists)
            {
                for (var i = 0; i < spsList.Count; i++)
                {
                    var s = spsList[i];
                    var d = new StdVideoH264SequenceParameterSet();
                    d.flags.constraint_set0_flag = (s.ConstraintFlags & 0x80) != 0;
                    d.flags.constraint_set1_flag = (s.ConstraintFlags & 0x40) != 0;
                    d.flags.constraint_set2_flag = (s.ConstraintFlags & 0x20) != 0;
                    d.flags.constraint_set3_flag = (s.ConstraintFlags & 0x10) != 0;
                    d.flags.constraint_set4_flag = (s.ConstraintFlags & 0x08) != 0;
                    d.flags.constraint_set5_flag = (s.ConstraintFlags & 0x04) != 0;
                    d.flags.direct_8x8_inference_flag = s.Direct8x8;
                    d.flags.mb_adaptive_frame_field_flag = s.Mbaff;
                    d.flags.frame_mbs_only_flag = s.FrameMbsOnly;
                    d.flags.delta_pic_order_always_zero_flag = s.DeltaPicOrderAlwaysZero;
                    d.flags.separate_colour_plane_flag = s.SeparateColourPlane;
                    d.flags.gaps_in_frame_num_value_allowed_flag = s.GapsAllowed;
                    d.flags.qpprime_y_zero_transform_bypass_flag = s.QpprimeBypass;
                    d.flags.frame_cropping_flag = s.Cropping;
                    d.flags.seq_scaling_matrix_present_flag = s.ScalingMatrixPresent;
                    d.profile_idc = s.ProfileIdc;
                    d.level_idc = LevelEnum(s.LevelIdc);
                    d.chroma_format_idc = s.ChromaFormatIdc;
                    d.seq_parameter_set_id = (byte)s.Id;
                    d.bit_depth_luma_minus8 = (byte)(s.BitDepthLuma - 8);
                    d.bit_depth_chroma_minus8 = (byte)(s.BitDepthChroma - 8);
                    d.log2_max_frame_num_minus4 = (byte)(s.Log2MaxFrameNum - 4);
                    d.pic_order_cnt_type = s.PocType;
                    d.offset_for_non_ref_pic = s.OffsetForNonRefPic;
                    d.offset_for_top_to_bottom_field = s.OffsetForTopToBottom;
                    d.log2_max_pic_order_cnt_lsb_minus4 = (byte)Math.Max(s.Log2MaxPocLsb - 4, 0);
                    d.num_ref_frames_in_pic_order_cnt_cycle = (byte)s.OffsetForRefFrame.Length;
                    d.max_num_ref_frames = (byte)s.MaxNumRefFrames;
                    d.pic_width_in_mbs_minus1 = (uint)(s.WidthMbs - 1);
                    d.pic_height_in_map_units_minus1 = (uint)(s.HeightMapUnits - 1);
                    d.frame_crop_left_offset = (uint)s.CropLeft;
                    d.frame_crop_right_offset = (uint)s.CropRight;
                    d.frame_crop_top_offset = (uint)s.CropTop;
                    d.frame_crop_bottom_offset = (uint)s.CropBottom;
                    if (s.OffsetForRefFrame.Length > 0)
                    {
                        var mem = (int*)NativeMemory.Alloc((nuint)(s.OffsetForRefFrame.Length * 4));
                        offsets[i] = (nint)mem;
                        for (var k = 0; k < s.OffsetForRefFrame.Length; k++)
                        {
                            mem[k] = s.OffsetForRefFrame[k];
                        }

                        d.pOffsetForRefFrame = mem;
                    }

                    if (s.ScalingMatrixPresent)
                    {
                        FillLists(&psl[i], s.ScalingPresentMask, s.ScalingUseDefaultMask, s.ScalingList4x4, s.ScalingList8x8);
                        d.pScalingLists = &psl[i];
                    }

                    sps[i] = d;
                }

                for (var i = 0; i < ppsList.Count; i++)
                {
                    var p = ppsList[i];
                    var d = new StdVideoH264PictureParameterSet();
                    d.flags.transform_8x8_mode_flag = p.Transform8x8;
                    d.flags.redundant_pic_cnt_present_flag = p.RedundantPicCntPresent;
                    d.flags.constrained_intra_pred_flag = p.ConstrainedIntraPred;
                    d.flags.deblocking_filter_control_present_flag = p.DeblockingFilterControlPresent;
                    d.flags.weighted_pred_flag = p.WeightedPred;
                    d.flags.bottom_field_pic_order_in_frame_present_flag = p.BottomFieldPicOrderInFramePresent;
                    d.flags.entropy_coding_mode_flag = p.EntropyCoding;
                    d.flags.pic_scaling_matrix_present_flag = p.ScalingMatrixPresent;
                    d.seq_parameter_set_id = (byte)p.SpsId;
                    d.pic_parameter_set_id = (byte)p.Id;
                    d.num_ref_idx_l0_default_active_minus1 = (byte)(p.NumRefIdxL0Default - 1);
                    d.num_ref_idx_l1_default_active_minus1 = (byte)(p.NumRefIdxL1Default - 1);
                    d.weighted_bipred_idc = p.WeightedBipredIdc;
                    d.pic_init_qp_minus26 = (sbyte)p.PicInitQpMinus26;
                    d.pic_init_qs_minus26 = (sbyte)p.PicInitQsMinus26;
                    d.chroma_qp_index_offset = (sbyte)p.ChromaQpIndexOffset;
                    d.second_chroma_qp_index_offset = (sbyte)p.SecondChromaQpIndexOffset;
                    if (p.ScalingMatrixPresent)
                    {
                        FillLists(&ppl[i], p.ScalingPresentMask, p.ScalingUseDefaultMask, p.ScalingList4x4, p.ScalingList8x8);
                        d.pScalingLists = &ppl[i];
                    }

                    pps[i] = d;
                }

                fixed (StdVideoH264SequenceParameterSet* psps = sps)
                fixed (StdVideoH264PictureParameterSet* ppps = pps)
                {
                    var add = VkVideoDecodeH264SessionParametersAddInfoKHR.Init();
                    add.stdSPSCount = (uint)sps.Length;
                    add.pStdSPSs = psps;
                    add.stdPPSCount = (uint)pps.Length;
                    add.pStdPPSs = ppps;
                    var h = VkVideoDecodeH264SessionParametersCreateInfoKHR.Init();
                    h.maxStdSPSCount = 32;
                    h.maxStdPPSCount = 256;
                    h.pParametersAddInfo = &add;
                    var ci = VkVideoSessionParametersCreateInfoKHR.Init();
                    ci.pNext = &h;
                    ci.videoSession = _session;
                    ulong prm;
                    Check(_api.vkCreateVideoSessionParametersKHR(_device, &ci, null, &prm), "vkCreateVideoSessionParametersKHR");
                    _params = prm;
                }
            }
        }
        finally
        {
            foreach (var o in offsets)
            {
                if (o != 0)
                {
                    NativeMemory.Free((void*)o);
                }
            }
        }

        _paramsDirty = false;
    }

    private static void FillLists(StdVideoH264ScalingLists* dst, ushort present, ushort useDefault, byte[] l4, byte[] l8)
    {
        *dst = default;
        dst->scaling_list_present_mask = present;
        dst->use_default_scaling_matrix_mask = useDefault;
        for (var i = 0; i < 6 * 16; i++)
        {
            dst->ScalingList4x4[i] = l4[i];
        }

        for (var i = 0; i < 6 * 64; i++)
        {
            dst->ScalingList8x8[i] = l8[i];
        }
    }

    private int FreeSlot()
    {
        for (var i = 0; i < _slots; i++)
        {
            if (!_slotBusy[i])
            {
                return i;
            }
        }

        // The stream holds more references than it declared: forget the oldest rather than fail.
        var drop = _dpb.Refs.Count > 0 ? _dpb.Refs[0] : null;
        if (drop is not null)
        {
            _dpb.Refs.Remove(drop);
            _slotBusy[drop.Slot] = false;
            return drop.Slot;
        }

        throw new MediaException("The decoded picture buffer is full.");
    }

    private VideoFrame DecodePicture(ReadOnlySpan<byte> sample, List<(int Start, int Length)> slices, H264SliceHeader h, H264Sps sps, H264Pps pps,
        int slot, int pocTop, int pocBottom, TimeSpan pts, TimeSpan duration)
    {
        // Bitstream: each slice NAL unit behind a start code, the buffer padded to the device's size alignment with zeros.
        long need = 0;
        foreach (var (_, length) in slices)
        {
            need += length + 4;
        }

        var padded = (need + (long)_bitAlignSize - 1) / (long)_bitAlignSize * (long)_bitAlignSize;
        if (padded > _bitstreamSize)
        {
            _api.vkDeviceWaitIdle(_device);
            GrowBitstream(Math.Max(padded, _bitstreamSize * 2));
        }

        var offsets = stackalloc uint[slices.Count];
        long o = 0;
        for (var i = 0; i < slices.Count; i++)
        {
            offsets[i] = (uint)o;
            _bitstreamMap[o] = 0;
            _bitstreamMap[o + 1] = 0;
            _bitstreamMap[o + 2] = 0;
            _bitstreamMap[o + 3] = 1;
            sample.Slice(slices[i].Start, slices[i].Length).CopyTo(new Span<byte>(_bitstreamMap + o + 4, slices[i].Length));
            o += slices[i].Length + 4;
        }

        new Span<byte>(_bitstreamMap + o, (int)(padded - o)).Clear();

        var isRef = h.NalRefIdc != 0;
        var refs = _dpb.Refs;
        var nRefs = refs.Count;
        var refRes = stackalloc VkVideoPictureResourceInfoKHR[nRefs + 2];
        var refSlots = stackalloc VkVideoReferenceSlotInfoKHR[nRefs + 2];
        var dpbInfo = stackalloc VkVideoDecodeH264DpbSlotInfoKHR[nRefs + 2];
        var stdRef = stackalloc StdVideoDecodeH264ReferenceInfo[nRefs + 2];
        var codedExtent = new VkExtent2D { width = (uint)_codedW, height = (uint)_codedH };

        for (var i = 0; i < nRefs; i++)
        {
            var r = refs[i];
            refRes[i] = VkVideoPictureResourceInfoKHR.Init();
            refRes[i].codedExtent = codedExtent;
            refRes[i].imageViewBinding = _view[r.Slot];
            stdRef[i] = default;
            stdRef[i].flags.used_for_long_term_reference = r.IsLong;
            stdRef[i].FrameNum = (ushort)(r.IsLong ? r.LongTermIdx : r.FrameNum);
            stdRef[i].PicOrderCnt[0] = r.PocTop;
            stdRef[i].PicOrderCnt[1] = r.PocBottom;
            dpbInfo[i] = VkVideoDecodeH264DpbSlotInfoKHR.Init();
            dpbInfo[i].pStdReferenceInfo = &stdRef[i];
            refSlots[i] = VkVideoReferenceSlotInfoKHR.Init();
            refSlots[i].pNext = &dpbInfo[i];
            refSlots[i].slotIndex = r.Slot;
            refSlots[i].pPictureResource = &refRes[i];
        }

        // The picture being decoded: its own slot when it becomes a reference, else a free slot or the separate output image.
        var curRes = VkVideoPictureResourceInfoKHR.Init();
        curRes.codedExtent = codedExtent;
        curRes.imageViewBinding = _coincide ? _view[slot] : _outView;
        var setupRes = VkVideoPictureResourceInfoKHR.Init();
        setupRes.codedExtent = codedExtent;
        setupRes.imageViewBinding = _view[slot];
        var curStd = new StdVideoDecodeH264ReferenceInfo();
        curStd.flags.used_for_long_term_reference = h.IsIdr && h.LongTermReference;
        curStd.FrameNum = (ushort)h.FrameNum;
        curStd.PicOrderCnt[0] = pocTop;
        curStd.PicOrderCnt[1] = pocBottom;
        var curDpb = VkVideoDecodeH264DpbSlotInfoKHR.Init();
        curDpb.pStdReferenceInfo = &curStd;
        var setup = VkVideoReferenceSlotInfoKHR.Init();
        setup.pNext = &curDpb;
        setup.slotIndex = slot;
        setup.pPictureResource = &setupRes;
        // In the begin-coding list the slot about to be activated has index -1.
        var beginSetup = VkVideoReferenceSlotInfoKHR.Init();
        beginSetup.slotIndex = -1;
        beginSetup.pPictureResource = &setupRes;

        var pic = new StdVideoDecodeH264PictureInfo();
        pic.flags.is_intra = h.IsIntra;
        pic.flags.IdrPicFlag = h.IsIdr;
        pic.flags.is_reference = isRef;
        pic.seq_parameter_set_id = (byte)sps.Id;
        pic.pic_parameter_set_id = (byte)pps.Id;
        pic.frame_num = (ushort)h.FrameNum;
        pic.idr_pic_id = (ushort)h.IdrPicId;
        pic.PicOrderCnt[0] = pocTop;
        pic.PicOrderCnt[1] = pocBottom;
        var h264Pic = VkVideoDecodeH264PictureInfoKHR.Init();
        h264Pic.pStdPictureInfo = &pic;
        h264Pic.sliceCount = (uint)slices.Count;
        h264Pic.pSliceOffsets = offsets;

        var di = VkVideoDecodeInfoKHR.Init();
        di.pNext = &h264Pic;
        di.srcBuffer = _bitstream;
        di.srcBufferOffset = 0;
        di.srcBufferRange = (ulong)padded;
        di.dstPictureResource = curRes;
        // A device that decodes into the picture buffer itself needs a setup slot even for a picture nothing refers to.
        var useSetup = isRef || _coincide;
        di.pSetupReferenceSlot = useSetup ? &setup : null;
        di.referenceSlotCount = (uint)nRefs;
        di.pReferenceSlots = refSlots;

        // Begin coding names the references and, for a reference picture, the slot to activate.
        var beginCount = nRefs + (useSetup ? 1 : 0);
        if (useSetup)
        {
            refSlots[nRefs] = beginSetup;
        }

        // Command buffer: layouts, decode, then (on the copy queue) the read-back.
        var cb = _decodeCb;
        Check(_api.vkResetCommandBuffer(cb, 0), "vkResetCommandBuffer");
        var bi = VkCommandBufferBeginInfo.Init();
        bi.flags = Vk.VK_COMMAND_BUFFER_USAGE_ONE_TIME_SUBMIT_BIT;
        Check(_api.vkBeginCommandBuffer(cb, &bi), "vkBeginCommandBuffer");

        var dstImage = _coincide ? _image[slot] : _outImage;
        var dstLayout = _coincide ? Vk.VK_IMAGE_LAYOUT_VIDEO_DECODE_DPB_KHR : Vk.VK_IMAGE_LAYOUT_VIDEO_DECODE_DST_KHR;
        if (_coincide)
        {
            if (_layout[slot] == 0)
            {
                Barrier(cb, dstImage, Vk.VK_IMAGE_LAYOUT_UNDEFINED, dstLayout, Vk.VK_PIPELINE_STAGE_2_NONE, 0, Vk.VK_PIPELINE_STAGE_2_VIDEO_DECODE_BIT_KHR, Vk.VK_ACCESS_2_VIDEO_DECODE_WRITE_BIT_KHR);
            }
        }
        else
        {
            Barrier(cb, dstImage, Vk.VK_IMAGE_LAYOUT_UNDEFINED, dstLayout, Vk.VK_PIPELINE_STAGE_2_NONE, 0, Vk.VK_PIPELINE_STAGE_2_VIDEO_DECODE_BIT_KHR, Vk.VK_ACCESS_2_VIDEO_DECODE_WRITE_BIT_KHR);
            if (isRef && _layout[slot] == 0)
            {
                Barrier(cb, _image[slot], Vk.VK_IMAGE_LAYOUT_UNDEFINED, Vk.VK_IMAGE_LAYOUT_VIDEO_DECODE_DPB_KHR, Vk.VK_PIPELINE_STAGE_2_NONE, 0, Vk.VK_PIPELINE_STAGE_2_VIDEO_DECODE_BIT_KHR, Vk.VK_ACCESS_2_VIDEO_DECODE_WRITE_BIT_KHR);
            }
        }

        _layout[slot] = 1;

        if (!_sessionReset)
        {
            var b0 = VkVideoBeginCodingInfoKHR.Init();
            b0.videoSession = _session;
            b0.videoSessionParameters = _params;
            _api.vkCmdBeginVideoCodingKHR(cb, &b0);
            var ctl = VkVideoCodingControlInfoKHR.Init();
            ctl.flags = Vk.VK_VIDEO_CODING_CONTROL_RESET_BIT_KHR;
            _api.vkCmdControlVideoCodingKHR(cb, &ctl);
            var e0 = VkVideoEndCodingInfoKHR.Init();
            _api.vkCmdEndVideoCodingKHR(cb, &e0);
            _sessionReset = true;
        }

        var begin = VkVideoBeginCodingInfoKHR.Init();
        begin.videoSession = _session;
        begin.videoSessionParameters = _params;
        begin.referenceSlotCount = (uint)beginCount;
        begin.pReferenceSlots = refSlots;
        _api.vkCmdBeginVideoCodingKHR(cb, &begin);
        _api.vkCmdDecodeVideoKHR(cb, &di);
        var end = VkVideoEndCodingInfoKHR.Init();
        _api.vkCmdEndVideoCodingKHR(cb, &end);
        Check(_api.vkEndCommandBuffer(cb), "vkEndCommandBuffer");
        Submit(_decodeQueue, cb, _decodeFence);

        // Read back: to transfer-source layout, copy both planes, and back to the reference layout.
        var ccb = _copyCb;
        Check(_api.vkResetCommandBuffer(ccb, 0), "vkResetCommandBuffer");
        Check(_api.vkBeginCommandBuffer(ccb, &bi), "vkBeginCommandBuffer");
        Barrier(ccb, dstImage, dstLayout, Vk.VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, Vk.VK_PIPELINE_STAGE_2_ALL_COMMANDS_BIT, Vk.VK_ACCESS_2_MEMORY_WRITE_BIT, Vk.VK_PIPELINE_STAGE_2_COPY_BIT, Vk.VK_ACCESS_2_TRANSFER_READ_BIT);
        var regions = stackalloc VkBufferImageCopy[2];
        regions[0] = default;
        regions[0].bufferOffset = 0;
        regions[0].imageSubresource.aspectMask = Vk.VK_IMAGE_ASPECT_PLANE_0_BIT;
        regions[0].imageSubresource.layerCount = 1;
        regions[0].imageExtent = new VkExtent3D { width = (uint)_codedW, height = (uint)_codedH, depth = 1 };
        regions[1] = default;
        regions[1].bufferOffset = (ulong)(_codedW * _codedH);
        regions[1].imageSubresource.aspectMask = Vk.VK_IMAGE_ASPECT_PLANE_1_BIT;
        regions[1].imageSubresource.layerCount = 1;
        regions[1].imageExtent = new VkExtent3D { width = (uint)(_codedW / 2), height = (uint)(_codedH / 2), depth = 1 };
        _api.vkCmdCopyImageToBuffer(ccb, dstImage, Vk.VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, _readback, 2, regions);
        if (_coincide)
        {
            Barrier(ccb, dstImage, Vk.VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, Vk.VK_IMAGE_LAYOUT_VIDEO_DECODE_DPB_KHR, Vk.VK_PIPELINE_STAGE_2_COPY_BIT, 0, Vk.VK_PIPELINE_STAGE_2_ALL_COMMANDS_BIT, Vk.VK_ACCESS_2_MEMORY_READ_BIT | Vk.VK_ACCESS_2_MEMORY_WRITE_BIT);
        }

        Check(_api.vkEndCommandBuffer(ccb), "vkEndCommandBuffer");
        Submit(_copyQueue, ccb, _copyFence);

        var f = VideoFrame.Rent(sps.Width, sps.Height, pts, duration);
        YuvConvert.Nv12ToBgra(_readbackMap, _codedW, _codedH, sps.CropX, sps.CropY, sps.Width, sps.Height, f.Writable, sps.Height >= 720);
        return f;
    }

    private void Submit(nint queue, nint cb, ulong fence)
    {
        var si = VkSubmitInfo.Init();
        si.commandBufferCount = 1;
        si.pCommandBuffers = &cb;
        Check(_api.vkQueueSubmit(queue, 1, &si, fence), "vkQueueSubmit");
        var f = fence;
        var r = _api.vkWaitForFences(_device, 1, &f, 1, 10_000_000_000UL);
        if (r != 0)
        {
            throw new MediaException($"The video decode queue did not finish (VkResult {r}).");
        }

        Check(_api.vkResetFences(_device, 1, &f), "vkResetFences");
    }

    private void Barrier(nint cb, ulong image, int oldLayout, int newLayout, ulong srcStage, ulong srcAccess, ulong dstStage, ulong dstAccess)
    {
        var b = VkImageMemoryBarrier2.Init();
        b.srcStageMask = srcStage;
        b.srcAccessMask = srcAccess;
        b.dstStageMask = dstStage;
        b.dstAccessMask = dstAccess;
        b.oldLayout = oldLayout;
        b.newLayout = newLayout;
        b.srcQueueFamilyIndex = Vk.VK_QUEUE_FAMILY_IGNORED;
        b.dstQueueFamilyIndex = Vk.VK_QUEUE_FAMILY_IGNORED;
        b.image = image;
        b.subresourceRange = new VkImageSubresourceRange { aspectMask = Vk.VK_IMAGE_ASPECT_COLOR_BIT, levelCount = 1, layerCount = 1 };
        var dep = VkDependencyInfo.Init();
        dep.imageMemoryBarrierCount = 1;
        dep.pImageMemoryBarriers = &b;
        _api.vkCmdPipelineBarrier2(cb, &dep);
    }
}

internal static unsafe class YuvConvert
{
    /// <summary>Converts a two-plane 8-bit 4:2:0 picture (luma, then interleaved Cb/Cr) in limited range to opaque BGRA, cropping to the visible rectangle.</summary>
    public static void Nv12ToBgra(byte* nv12, int codedW, int codedH, int cropX, int cropY, int w, int h, Span<byte> bgra, bool bt709)
    {
        var luma = nv12;
        var chroma = nv12 + codedW * codedH;
        int rv = bt709 ? 459 : 409, gu = bt709 ? 55 : 100, gv = bt709 ? 136 : 208, bu = bt709 ? 541 : 516;
        for (var y = 0; y < h; y++)
        {
            var sy = y + cropY;
            var yRow = luma + sy * codedW;
            var cRow = chroma + (sy >> 1) * codedW;
            var o = y * w * 4;
            for (var x = 0; x < w; x++)
            {
                var sx = x + cropX;
                var c = 298 * (yRow[sx] - 16) + 128;
                var cb = cRow[(sx & ~1)] - 128;
                var cr = cRow[(sx & ~1) + 1] - 128;
                bgra[o] = Clamp((c + bu * cb) >> 8);
                bgra[o + 1] = Clamp((c - gu * cb - gv * cr) >> 8);
                bgra[o + 2] = Clamp((c + rv * cr) >> 8);
                bgra[o + 3] = 255;
                o += 4;
            }
        }
    }

    private static byte Clamp(int v) => (byte)(v < 0 ? 0 : v > 255 ? 255 : v);
}
