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
    private static readonly Dictionary<int, List<VulkanVideoDevice>> s_devices = [];
    private static nint[]? s_physical;
    private static nint s_instance;
    private static bool s_instanceFailed;
    private static string s_reason = "no Vulkan library was found";

    public static VulkanApi? Api => VulkanApi.TryLoad();

    public static nint Instance => s_instance;

    /// <summary>Why no device was found, for the error message.</summary>
    public static string Reason => s_reason;

    /// <summary>Devices that decode the codec operation (a <c>VK_VIDEO_CODEC_OPERATION_DECODE_*</c> bit), best first: discrete, then integrated. <c>ONEPLATFORM_MEDIA_VULKAN_DEVICE</c> (a device index) picks one.</summary>
    public static List<VulkanVideoDevice> Devices(int operation)
    {
        lock (s_lock)
        {
            if (!s_devices.TryGetValue(operation, out var list))
            {
                list = Probe(operation);
                s_devices[operation] = list;
            }

            return list;
        }
    }

    /// <summary>The device and loader for a codec, or <see cref="MediaUnsupportedException"/> naming what was expected.</summary>
    public static VulkanVideoDevice Pick(int operation, string codecName, string label, string extensionSuffix, out VulkanApi api)
    {
        var devices = Devices(operation);
        if (devices.Count == 0 || Api is not { HasVideoCommands: true } a)
        {
            throw new MediaUnsupportedException(codecName, $"No hardware decoder for {codecName} video: expected a graphics driver with Vulkan Video decode (VK_KHR_video_decode_queue and VK_KHR_video_decode_{extensionSuffix}); {Reason}.");
        }

        api = a;
        return devices[0];
    }

    public static string ExtensionFor(int operation) => operation switch
    {
        Vk.VK_VIDEO_CODEC_OPERATION_DECODE_H264_BIT_KHR => "VK_KHR_video_decode_h264",
        Vk.VK_VIDEO_CODEC_OPERATION_DECODE_H265_BIT_KHR => "VK_KHR_video_decode_h265",
        Vk.VK_VIDEO_CODEC_OPERATION_DECODE_AV1_BIT_KHR => "VK_KHR_video_decode_av1",
        _ => "VK_KHR_video_decode_vp9",
    };

    /// <summary>
    /// Whether a machine could have a device this decoder accepts, decided without touching the Vulkan loader. Only NVIDIA's driver is used
    /// unless <c>ONEPLATFORM_MEDIA_VULKAN_ALLOW_UNVERIFIED=1</c>, so with no NVIDIA display adapter on the PCI bus there is nothing to find, and
    /// asking the loader would only map every installed driver (a software one among them) to learn that. Starting those drivers on a
    /// thread while another draws with one is where the first probe used to fault. Where the bus cannot be read the answer is "maybe".
    /// </summary>
    internal static bool MayHaveDevice()
    {
        if (Environment.GetEnvironmentVariable("ONEPLATFORM_MEDIA_VULKAN_ALLOW_UNVERIFIED") == "1")
        {
            return true;
        }

        return HasNvidiaAdapter("/sys/bus/pci/devices");
    }

    internal static bool HasNvidiaAdapter(string pciDevices)
    {
        try
        {
            if (!Directory.Exists(pciDevices))
            {
                return true;
            }

            foreach (var dir in Directory.EnumerateDirectories(pciDevices))
            {
                // PCI vendor 0x10de is NVIDIA; class 0x03xxxx is a display controller (not the audio function beside it).
                if (ReadHex(Path.Combine(dir, "vendor")) == "0x10de" && ReadHex(Path.Combine(dir, "class")).StartsWith("0x03", StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    private static string ReadHex(string file)
    {
        try
        {
            return File.ReadAllText(file).Trim().ToLowerInvariant();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "";
        }
    }

    private static List<VulkanVideoDevice> Probe(int operation)
    {
        var result = new List<VulkanVideoDevice>();
        if (!MayHaveDevice())
        {
            s_reason = "no NVIDIA graphics adapter is present, and other drivers need ONEPLATFORM_MEDIA_VULKAN_ALLOW_UNVERIFIED=1";
            return result;
        }

        // The loader reads its VK_* variables while it starts; the family's environment writes are excluded for that long (NativeEnvironment.Gate).
        lock (NativeEnvironment.Gate)
        {
            return ProbeLocked(operation, result);
        }
    }

    private static List<VulkanVideoDevice> ProbeLocked(int operation, List<VulkanVideoDevice> result)
    {
        var api = VulkanApi.TryLoad();
        if (api is null)
        {
            return result;
        }

        if (s_instanceFailed)
        {
            return result;
        }

        if (s_physical is null)
        {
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
                    // Asking again would map every driver again for the same answer.
                    s_reason = $"vkCreateInstance failed ({r})";
                    s_instanceFailed = true;
                    return result;
                }

                api.LoadInstance(inst);
                s_instance = inst;
            }

            uint count = 0;
            if (api.vkEnumeratePhysicalDevices(s_instance, &count, null) < 0)
            {
                count = 0;
            }

            var found = new nint[count];
            fixed (nint* pd = found)
            {
                // A device can appear or go between the two calls; the second call says how many it filled (and VK_INCOMPLETE is fine).
                if (count > 0 && api.vkEnumeratePhysicalDevices(s_instance, &count, pd) < 0)
                {
                    count = 0;
                }
            }

            s_physical = count == found.Length ? found : found[..(int)count];
        }

        if (s_physical.Length == 0)
        {
            s_reason = "the Vulkan loader lists no device";
            return result;
        }

        var wanted = Environment.GetEnvironmentVariable("ONEPLATFORM_MEDIA_VULKAN_DEVICE");
        for (var i = 0; i < s_physical.Length; i++)
        {
            if (wanted is not null && int.TryParse(wanted, out var w) && w != i)
            {
                continue;
            }

            if (TryDevice(api, s_physical[i], operation, out var dev))
            {
                result.Add(dev);
            }
        }

        result.Sort((a, b) => Rank(a).CompareTo(Rank(b)));
        s_reason = result.Count == 0 ? $"no verified (NVIDIA) Vulkan device has a video decode queue with {ExtensionFor(operation)}; other drivers need ONEPLATFORM_MEDIA_VULKAN_ALLOW_UNVERIFIED=1" : "";
        return result;
    }

    private static int Rank(VulkanVideoDevice d) => d.DeviceType == 2 ? 0 : d.DeviceType == 1 ? 1 : 2;

    private static bool TryDevice(VulkanApi api, nint pd, int operation, out VulkanVideoDevice dev)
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
        string[] needed = ["VK_KHR_video_queue", "VK_KHR_video_decode_queue", ExtensionFor(operation)];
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
        // Only NVIDIA's driver has been verified with this decoder. Mesa's RADV raised VCN page faults on an AMD iGPU in testing, which
        // can wedge the kernel driver, so other vendors are used only when asked for with ONEPLATFORM_MEDIA_VULKAN_ALLOW_UNVERIFIED=1.
        if (props.vendorID != 0x10DE && Environment.GetEnvironmentVariable("ONEPLATFORM_MEDIA_VULKAN_ALLOW_UNVERIFIED") != "1")
        {
            return false;
        }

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
                if ((flags & Vk.VK_QUEUE_VIDEO_DECODE_BIT_KHR) != 0 && ((uint)pv[i].videoCodecOperations & (uint)operation) != 0 && decode < 0)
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
