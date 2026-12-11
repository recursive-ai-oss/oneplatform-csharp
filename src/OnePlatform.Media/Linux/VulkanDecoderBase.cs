using System.Runtime.InteropServices;

namespace OnePlatform.Media.Linux;

/// <summary>
/// What every Vulkan Video decoder shares (Vulkan specification, "Video Decode Operations"): the device and queues, the
/// session with its memory and picture buffer, the bitstream upload, and the read-back of the decoded picture. A codec
/// subclass supplies the profile, the session parameters and the per-picture decode call.
/// </summary>
internal abstract unsafe class VulkanDecoderBase : IVideoDecoder
{
    private const uint DecodeSrcUsage = 0x2000;   // VK_BUFFER_USAGE_VIDEO_DECODE_SRC_BIT_KHR

    protected readonly VulkanApi _api;
    protected readonly VulkanVideoDevice _dev;
    protected readonly PriorityQueue<VideoFrame, long> _reorder = new();
    protected readonly string _codec;

    protected nint _device, _decodeQueue, _copyQueue, _decodeCb, _copyCb;
    protected ulong _decodePool, _copyPool, _decodeFence, _copyFence;
    protected VkPhysicalDeviceMemoryProperties _mem;
    protected bool _created;

    // Session state, rebuilt when the picture size or reference count changes.
    protected ulong _session, _params;
    protected bool _paramsDirty = true;
    protected bool _sessionReset;
    protected int _codedW, _codedH, _slots, _imgW, _imgH;

    /// <summary>Bits per sample of the stream being decoded (8 or 10); a subclass sets it from the stream's parameter sets before <c>EnsureSession</c>. Ten-bit pictures are kept as 16-bit samples, the value in the high ten bits.</summary>
    protected int _bitDepth = 8;
    private int _sessionDepth = 8;

    /// <summary>Bytes per luma or chroma sample in the read-back buffer.</summary>
    protected int BytesPerSample => _bitDepth > 8 ? 2 : 1;
    protected bool _coincide;
    protected uint _format;
    protected ulong[] _image = [], _view = [], _imageMem = [];
    protected int[] _layout = [];        // 0 undefined, 1 decode DPB layout
    protected ulong _outImage, _outView, _outMem;
    protected ulong[] _sessionMem = [];
    protected ulong _bitstream, _bitstreamMem;
    protected long _bitstreamSize;
    protected byte* _bitstreamMap;
    protected ulong _readback, _readbackMem;
    protected byte* _readbackMap;
    protected ulong _bitAlignOffset = 1, _bitAlignSize = 1;
    protected VkVideoProfileListInfoKHR _profileList;
    protected readonly bool[] _slotBusy = new bool[18];

    protected VkVideoCapabilitiesKHR* _caps = (VkVideoCapabilitiesKHR*)NativeMemory.AllocZeroed((nuint)sizeof(VkVideoCapabilitiesKHR));
    protected VkVideoProfileInfoKHR* _profile = (VkVideoProfileInfoKHR*)NativeMemory.AllocZeroed((nuint)sizeof(VkVideoProfileInfoKHR));
    protected VkVideoDecodeCapabilitiesKHR* _decCaps = (VkVideoDecodeCapabilitiesKHR*)NativeMemory.AllocZeroed((nuint)sizeof(VkVideoDecodeCapabilitiesKHR));
    protected void* _codecProfile = NativeMemory.AllocZeroed(512);
    protected void* _codecCaps = NativeMemory.AllocZeroed(512);

    /// <summary>The device extension that adds the codec (VK_KHR_video_decode_*).</summary>
    protected abstract string CodecExtension { get; }

    /// <summary>The codec's name in messages.</summary>
    protected abstract string CodecLabel { get; }

    /// <summary>Fills <c>_profile</c>'s codec operation and <c>_codecProfile</c>, and chains <c>_codecCaps</c> after the decode capabilities.</summary>
    protected abstract void InitProfile();

    /// <summary>Uploads the stream's parameter sets to the session (a new VkVideoSessionParametersKHR in <c>_params</c>).</summary>
    protected abstract void CreateParameters();

    /// <summary>The codec's reordering delay in pictures.</summary>
    protected int _reorderDepth;

    /// <summary>Diagnostic line for <c>ONEPLATFORM_MEDIA_TRACE</c>: to the error stream and, when <c>ONEPLATFORM_MEDIA_TRACE_FILE</c> names a file, appended there (test runners swallow the stream until a test ends).</summary>
    protected static void Trace(string line)
    {
        Console.Error.WriteLine(line);
        if (Environment.GetEnvironmentVariable("ONEPLATFORM_MEDIA_TRACE_FILE") is { Length: > 0 } f)
        {
            File.AppendAllText(f, line + "\n");
        }
    }

    protected VulkanDecoderBase(string codec, VulkanVideoDevice dev, VulkanApi api)
    {
        _codec = codec;
        _dev = dev;
        _api = api;
    }

    public void Decode(ReadOnlySpan<byte> sample, TimeSpan pts, TimeSpan duration, List<VideoFrame> output)
    {
        DecodeSample(sample, pts, duration);
        while (_reorder.Count > _reorderDepth)
        {
            output.Add(_reorder.Dequeue());
        }
    }

    /// <summary>Decodes the pictures in one container sample and queues them with <c>_reorder</c>.</summary>
    protected abstract void DecodeSample(ReadOnlySpan<byte> sample, TimeSpan pts, TimeSpan duration);

    public void Flush(List<VideoFrame> output)
    {
        while (_reorder.Count > 0)
        {
            output.Add(_reorder.Dequeue());
        }
    }

    public virtual void Reset()
    {
        while (_reorder.Count > 0)
        {
            _reorder.Dequeue().Dispose();
        }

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

        NativeMemory.Free(_caps);
        NativeMemory.Free(_profile);
        NativeMemory.Free(_decCaps);
        NativeMemory.Free(_codecProfile);
        NativeMemory.Free(_codecCaps);
        _caps = null;
        _profile = null;
        _decCaps = null;
        _codecProfile = null;
        _codecCaps = null;
    }

    protected static void Check(int result, string what)
    {
        if (result != 0)
        {
            throw new MediaException($"Vulkan {what} failed (VkResult {result}).");
        }
    }

    protected void CreateDevice()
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
        var exts = new[] { Vk.VK_KHR_VIDEO_QUEUE_EXTENSION_NAME, Vk.VK_KHR_VIDEO_DECODE_QUEUE_EXTENSION_NAME, CodecExtension };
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

    protected (ulong Pool, nint Cb, ulong Fence) NewSubmitter(uint family)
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

    protected int FindMemory(uint typeBits, uint required, uint preferred)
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

    protected ulong Allocate(VkMemoryRequirements req, uint required, uint preferred, string what)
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


    protected void EnsureSession(int codedW, int codedH, int slots)
    {
        if (_session != 0 && (_codedW != codedW || _codedH != codedH || _slots < slots || _sessionDepth != _bitDepth))
        {
            _api.vkDeviceWaitIdle(_device);
            DestroySession();
            _paramsDirty = true;
        }

        if (_session == 0)
        {
            CreateSession(codedW, codedH, slots);
        }

        if (_paramsDirty || _params == 0)
        {
            CreateParameters();
        }
    }

    private void CreateSession(int codedW, int codedH, int slots)
    {
        _codedW = codedW;
        _codedH = codedH;
        _slots = slots;
        _sessionDepth = _bitDepth;
        *_profile = VkVideoProfileInfoKHR.Init();
        *_decCaps = VkVideoDecodeCapabilitiesKHR.Init();
        *_caps = VkVideoCapabilitiesKHR.Init();
        InitProfile();
        _profile->chromaSubsampling = Vk.VK_VIDEO_CHROMA_SUBSAMPLING_420_BIT_KHR;
        _profile->lumaBitDepth = (uint)(_bitDepth > 8 ? Vk.VK_VIDEO_COMPONENT_BIT_DEPTH_10_BIT_KHR : Vk.VK_VIDEO_COMPONENT_BIT_DEPTH_8_BIT_KHR);
        _profile->chromaBitDepth = _profile->lumaBitDepth;
        var pp = _profile;
        fixed (VkVideoProfileListInfoKHR* pl = &_profileList)
        {
            _profileList = VkVideoProfileListInfoKHR.Init();
            _profileList.profileCount = 1;
            _profileList.pProfiles = pp;

            _decCaps->pNext = _codecCaps;
            _caps->pNext = _decCaps;
            var cr = _api.vkGetPhysicalDeviceVideoCapabilitiesKHR(_dev.Physical, pp, _caps);
            if (cr != 0)
            {
                throw new MediaUnsupportedException(_codec, $"The device {_dev.Name} cannot decode this {CodecLabel} profile (vkGetPhysicalDeviceVideoCapabilitiesKHR returned {cr}).");
            }

            _caps->pNext = null;
            var decCaps = *_decCaps;
            _coincide = (decCaps.flags & Vk.VK_VIDEO_DECODE_CAPABILITY_DPB_AND_OUTPUT_COINCIDE_BIT_KHR) != 0;
            _bitAlignOffset = Math.Max(_caps->minBitstreamBufferOffsetAlignment, 1);
            _bitAlignSize = Math.Max(_caps->minBitstreamBufferSizeAlignment, 1);
            if (_codedW > _caps->maxCodedExtent.width || _codedH > _caps->maxCodedExtent.height)
            {
                throw new MediaUnsupportedException(_codec, $"The device {_dev.Name} decodes pictures up to {_caps->maxCodedExtent.width}x{_caps->maxCodedExtent.height}; the stream is {_codedW}x{_codedH}.");
            }

            if (slots > _caps->maxDpbSlots || slots - 1 > _caps->maxActiveReferencePictures)
            {
                throw new MediaUnsupportedException(_codec, $"The stream needs {slots - 1} reference pictures; the device {_dev.Name} keeps {_caps->maxActiveReferencePictures}.");
            }

            var gw = Math.Max(_caps->pictureAccessGranularity.width, 1);
            var gh = Math.Max(_caps->pictureAccessGranularity.height, 1);
            _imgW = (int)((((uint)_codedW + gw - 1) / gw) * gw);
            _imgH = (int)((((uint)_codedH + gh - 1) / gh) * gh);
            _format = PickFormat(pl, (uint)(_coincide ? (Vk.VK_IMAGE_USAGE_VIDEO_DECODE_DST_BIT_KHR | Vk.VK_IMAGE_USAGE_VIDEO_DECODE_DPB_BIT_KHR | Vk.VK_IMAGE_USAGE_TRANSFER_SRC_BIT) : Vk.VK_IMAGE_USAGE_VIDEO_DECODE_DPB_BIT_KHR), out var dpbTiling, out var dpbFlags);

            var si = VkVideoSessionCreateInfoKHR.Init();
            si.queueFamilyIndex = _dev.DecodeFamily;
            si.pVideoProfile = pp;
            si.pictureFormat = (int)_format;
            si.maxCodedExtent = new VkExtent2D { width = (uint)Math.Max(_codedW, (int)_caps->minCodedExtent.width), height = (uint)Math.Max(_codedH, (int)_caps->minCodedExtent.height) };
            si.referencePictureFormat = (int)_format;
            si.maxDpbSlots = (uint)slots;
            si.maxActiveReferencePictures = (uint)(slots - 1);
            var hv = &_caps->stdHeaderVersion;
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

            // Read-back buffer for both planes (4:2:0: luma, then chroma pairs; 16-bit samples for ten-bit pictures).
            var rbSize = (ulong)(_codedW * _codedH * 3 / 2 * BytesPerSample);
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


    // VK_FORMAT_G10X6_B10X6R10X6_2PLANE_420_UNORM_3PACK16: P010's layout, 16-bit samples with the ten bits on top.
    private const int FormatP010 = 1000330003;

    protected uint PickFormat(VkVideoProfileListInfoKHR* profileList, uint usage, out int tiling, out uint createFlags)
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
                if (pp[i].format == (_bitDepth > 8 ? FormatP010 : Vk.VK_FORMAT_G8_B8R8_2PLANE_420_UNORM))
                {
                    tiling = pp[i].imageTiling;
                    createFlags = pp[i].imageCreateFlags;
                    return (uint)pp[i].format;
                }
            }
        }

        throw new MediaUnsupportedException(_codec, $"The device {_dev.Name} has no {_bitDepth}-bit 4:2:0 two-plane picture format for {CodecLabel} decode.");
    }

    protected (ulong Image, ulong View, ulong Memory) NewImage(VkVideoProfileListInfoKHR* profileList, uint usage, int tiling, uint createFlags)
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

    protected void GrowBitstream(long size)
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

    protected void DestroySession()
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


    protected void Submit(nint queue, nint cb, ulong fence)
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

    protected void Barrier(nint cb, ulong image, int oldLayout, int newLayout, ulong srcStage, ulong srcAccess, ulong dstStage, ulong dstAccess)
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

    /// <summary>
    /// Records and runs one decode: layouts, the codec's decode command, then the read-back of the picture into <c>_readbackMap</c>.
    /// <paramref name="refSlots"/> holds <paramref name="nRefs"/> references with room for one more entry.
    /// </summary>
    protected void RunDecode(void* codecPic, long range, int slot, bool isRef, VkVideoReferenceSlotInfoKHR* refSlots, int nRefs, void* setupDpbInfo)
        => RunDecode(codecPic, range, slot, isRef, refSlots, nRefs, refSlots, nRefs, setupDpbInfo);

    /// <summary>As above, with a begin-coding list (every active reference, room for one more entry) apart from the references the picture uses.</summary>
    protected void RunDecode(void* codecPic, long range, int slot, bool isRef, VkVideoReferenceSlotInfoKHR* refSlots, int nRefs, VkVideoReferenceSlotInfoKHR* beginRefs, int nBegin, void* setupDpbInfo)
    {
        var codedExtent = new VkExtent2D { width = (uint)_codedW, height = (uint)_codedH };
        var padded = range;
        var curRes = VkVideoPictureResourceInfoKHR.Init();
        curRes.codedExtent = codedExtent;
        curRes.imageViewBinding = _coincide ? _view[slot] : _outView;
        var setupRes = VkVideoPictureResourceInfoKHR.Init();
        setupRes.codedExtent = codedExtent;
        setupRes.imageViewBinding = _view[slot];
        var setup = VkVideoReferenceSlotInfoKHR.Init();
        setup.pNext = setupDpbInfo;
        setup.slotIndex = slot;
        setup.pPictureResource = &setupRes;
        // In the begin-coding list the slot about to be activated has index -1.
        var beginSetup = VkVideoReferenceSlotInfoKHR.Init();
        beginSetup.slotIndex = -1;
        beginSetup.pPictureResource = &setupRes;

        var di = VkVideoDecodeInfoKHR.Init();
        di.pNext = codecPic;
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
        var beginCount = nBegin + (useSetup ? 1 : 0);
        if (useSetup)
        {
            beginRefs[nBegin] = beginSetup;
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
        begin.pReferenceSlots = beginRefs;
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
        regions[1].bufferOffset = (ulong)(_codedW * _codedH * BytesPerSample);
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
    }
}
