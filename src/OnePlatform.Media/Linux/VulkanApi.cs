using System.Runtime.InteropServices;

namespace OnePlatform.Media.Linux;

/// <summary>
/// The Vulkan entry points the video decoder calls, loaded by name from the system's Vulkan loader (Vulkan specification, "Command
/// Function Pointers"). Handles are 64-bit integers for non-dispatchable objects and pointers for dispatchable ones.
/// </summary>
internal sealed unsafe class VulkanApi
{
    private static VulkanApi? s_instance;
    private static bool s_tried;
    private static readonly object s_loadLock = new();

    private readonly nint _getInstanceProc;
    public delegate* unmanaged<VkInstanceCreateInfo*, void*, nint*, int> vkCreateInstance;
    public delegate* unmanaged<nint, nint, void> vkDestroyInstance;
    public delegate* unmanaged<nint, uint*, nint*, int> vkEnumeratePhysicalDevices;
    public delegate* unmanaged<nint, VkPhysicalDeviceProperties*, void> vkGetPhysicalDeviceProperties;
    public delegate* unmanaged<nint, VkPhysicalDeviceMemoryProperties*, void> vkGetPhysicalDeviceMemoryProperties;
    public delegate* unmanaged<nint, uint*, VkQueueFamilyProperties2*, void> vkGetPhysicalDeviceQueueFamilyProperties2;
    public delegate* unmanaged<nint, byte*, uint*, void*, int> vkEnumerateDeviceExtensionProperties;
    public delegate* unmanaged<nint, VkVideoProfileInfoKHR*, VkVideoCapabilitiesKHR*, int> vkGetPhysicalDeviceVideoCapabilitiesKHR;
    public delegate* unmanaged<nint, VkPhysicalDeviceVideoFormatInfoKHR*, uint*, VkVideoFormatPropertiesKHR*, int> vkGetPhysicalDeviceVideoFormatPropertiesKHR;
    public delegate* unmanaged<nint, VkDeviceCreateInfo*, void*, nint*, int> vkCreateDevice;
    public delegate* unmanaged<nint, void*, void> vkDestroyDevice;
    public delegate* unmanaged<nint, uint, uint, nint*, void> vkGetDeviceQueue;
    public delegate* unmanaged<nint, VkCommandPoolCreateInfo*, void*, ulong*, int> vkCreateCommandPool;
    public delegate* unmanaged<nint, ulong, void*, void> vkDestroyCommandPool;
    public delegate* unmanaged<nint, VkCommandBufferAllocateInfo*, nint*, int> vkAllocateCommandBuffers;
    public delegate* unmanaged<nint, VkCommandBufferBeginInfo*, int> vkBeginCommandBuffer;
    public delegate* unmanaged<nint, int> vkEndCommandBuffer;
    public delegate* unmanaged<nint, uint, int> vkResetCommandBuffer;
    public delegate* unmanaged<nint, uint, VkSubmitInfo*, ulong, int> vkQueueSubmit;
    public delegate* unmanaged<nint, VkFenceCreateInfo*, void*, ulong*, int> vkCreateFence;
    public delegate* unmanaged<nint, ulong, void*, void> vkDestroyFence;
    public delegate* unmanaged<nint, uint, ulong*, uint, ulong, int> vkWaitForFences;
    public delegate* unmanaged<nint, uint, ulong*, int> vkResetFences;
    public delegate* unmanaged<nint, VkImageCreateInfo*, void*, ulong*, int> vkCreateImage;
    public delegate* unmanaged<nint, ulong, void*, void> vkDestroyImage;
    public delegate* unmanaged<nint, ulong, VkMemoryRequirements*, void> vkGetImageMemoryRequirements;
    public delegate* unmanaged<nint, VkMemoryAllocateInfo*, void*, ulong*, int> vkAllocateMemory;
    public delegate* unmanaged<nint, ulong, void*, void> vkFreeMemory;
    public delegate* unmanaged<nint, ulong, ulong, ulong, int> vkBindImageMemory;
    public delegate* unmanaged<nint, VkImageViewCreateInfo*, void*, ulong*, int> vkCreateImageView;
    public delegate* unmanaged<nint, ulong, void*, void> vkDestroyImageView;
    public delegate* unmanaged<nint, VkBufferCreateInfo*, void*, ulong*, int> vkCreateBuffer;
    public delegate* unmanaged<nint, ulong, void*, void> vkDestroyBuffer;
    public delegate* unmanaged<nint, ulong, VkMemoryRequirements*, void> vkGetBufferMemoryRequirements;
    public delegate* unmanaged<nint, ulong, ulong, ulong, int> vkBindBufferMemory;
    public delegate* unmanaged<nint, ulong, ulong, ulong, uint, void**, int> vkMapMemory;
    public delegate* unmanaged<nint, ulong, void> vkUnmapMemory;
    public delegate* unmanaged<nint, VkDependencyInfo*, void> vkCmdPipelineBarrier2;
    public delegate* unmanaged<nint, ulong, int, ulong, uint, VkBufferImageCopy*, void> vkCmdCopyImageToBuffer;
    public delegate* unmanaged<nint, VkVideoSessionCreateInfoKHR*, void*, ulong*, int> vkCreateVideoSessionKHR;
    public delegate* unmanaged<nint, ulong, void*, void> vkDestroyVideoSessionKHR;
    public delegate* unmanaged<nint, ulong, uint*, VkVideoSessionMemoryRequirementsKHR*, int> vkGetVideoSessionMemoryRequirementsKHR;
    public delegate* unmanaged<nint, ulong, uint, VkBindVideoSessionMemoryInfoKHR*, int> vkBindVideoSessionMemoryKHR;
    public delegate* unmanaged<nint, VkVideoSessionParametersCreateInfoKHR*, void*, ulong*, int> vkCreateVideoSessionParametersKHR;
    public delegate* unmanaged<nint, ulong, void*, void> vkDestroyVideoSessionParametersKHR;
    public delegate* unmanaged<nint, VkVideoBeginCodingInfoKHR*, void> vkCmdBeginVideoCodingKHR;
    public delegate* unmanaged<nint, VkVideoEndCodingInfoKHR*, void> vkCmdEndVideoCodingKHR;
    public delegate* unmanaged<nint, VkVideoCodingControlInfoKHR*, void> vkCmdControlVideoCodingKHR;
    public delegate* unmanaged<nint, VkVideoDecodeInfoKHR*, void> vkCmdDecodeVideoKHR;
    public delegate* unmanaged<nint, int> vkDeviceWaitIdle;

    private VulkanApi(nint getInstanceProc)
    {
        _getInstanceProc = getInstanceProc;
        vkCreateInstance = (delegate* unmanaged<VkInstanceCreateInfo*, void*, nint*, int>)Proc(0, "vkCreateInstance");
    }

    /// <summary>The loader, or null when the system has no Vulkan library.</summary>
    public static VulkanApi? TryLoad()
    {
        // Two threads opening a video at once must not see the loader half-loaded.
        lock (s_loadLock)
        {
            if (s_tried)
            {
                return s_instance;
            }

            if (NativeLibrary.TryLoad("libvulkan.so.1", out var lib) && NativeLibrary.TryGetExport(lib, "vkGetInstanceProcAddr", out var gipa))
            {
                s_instance = new VulkanApi(gipa);
            }

            s_tried = true;
            return s_instance;
        }
    }

    /// <summary>Loads every other command through the instance; the loader routes device commands to the device they are used with.</summary>
    public void LoadInstance(nint instance)
    {
        vkDestroyInstance = (delegate* unmanaged<nint, nint, void>)Proc(instance, "vkDestroyInstance");
        vkEnumeratePhysicalDevices = (delegate* unmanaged<nint, uint*, nint*, int>)Proc(instance, "vkEnumeratePhysicalDevices");
        vkGetPhysicalDeviceProperties = (delegate* unmanaged<nint, VkPhysicalDeviceProperties*, void>)Proc(instance, "vkGetPhysicalDeviceProperties");
        vkGetPhysicalDeviceMemoryProperties = (delegate* unmanaged<nint, VkPhysicalDeviceMemoryProperties*, void>)Proc(instance, "vkGetPhysicalDeviceMemoryProperties");
        vkGetPhysicalDeviceQueueFamilyProperties2 = (delegate* unmanaged<nint, uint*, VkQueueFamilyProperties2*, void>)Proc(instance, "vkGetPhysicalDeviceQueueFamilyProperties2");
        vkEnumerateDeviceExtensionProperties = (delegate* unmanaged<nint, byte*, uint*, void*, int>)Proc(instance, "vkEnumerateDeviceExtensionProperties");
        vkGetPhysicalDeviceVideoCapabilitiesKHR = (delegate* unmanaged<nint, VkVideoProfileInfoKHR*, VkVideoCapabilitiesKHR*, int>)Proc(instance, "vkGetPhysicalDeviceVideoCapabilitiesKHR");
        vkGetPhysicalDeviceVideoFormatPropertiesKHR = (delegate* unmanaged<nint, VkPhysicalDeviceVideoFormatInfoKHR*, uint*, VkVideoFormatPropertiesKHR*, int>)Proc(instance, "vkGetPhysicalDeviceVideoFormatPropertiesKHR");
        vkCreateDevice = (delegate* unmanaged<nint, VkDeviceCreateInfo*, void*, nint*, int>)Proc(instance, "vkCreateDevice");
        vkDestroyDevice = (delegate* unmanaged<nint, void*, void>)Proc(instance, "vkDestroyDevice");
        vkGetDeviceQueue = (delegate* unmanaged<nint, uint, uint, nint*, void>)Proc(instance, "vkGetDeviceQueue");
        vkCreateCommandPool = (delegate* unmanaged<nint, VkCommandPoolCreateInfo*, void*, ulong*, int>)Proc(instance, "vkCreateCommandPool");
        vkDestroyCommandPool = (delegate* unmanaged<nint, ulong, void*, void>)Proc(instance, "vkDestroyCommandPool");
        vkAllocateCommandBuffers = (delegate* unmanaged<nint, VkCommandBufferAllocateInfo*, nint*, int>)Proc(instance, "vkAllocateCommandBuffers");
        vkBeginCommandBuffer = (delegate* unmanaged<nint, VkCommandBufferBeginInfo*, int>)Proc(instance, "vkBeginCommandBuffer");
        vkEndCommandBuffer = (delegate* unmanaged<nint, int>)Proc(instance, "vkEndCommandBuffer");
        vkResetCommandBuffer = (delegate* unmanaged<nint, uint, int>)Proc(instance, "vkResetCommandBuffer");
        vkQueueSubmit = (delegate* unmanaged<nint, uint, VkSubmitInfo*, ulong, int>)Proc(instance, "vkQueueSubmit");
        vkCreateFence = (delegate* unmanaged<nint, VkFenceCreateInfo*, void*, ulong*, int>)Proc(instance, "vkCreateFence");
        vkDestroyFence = (delegate* unmanaged<nint, ulong, void*, void>)Proc(instance, "vkDestroyFence");
        vkWaitForFences = (delegate* unmanaged<nint, uint, ulong*, uint, ulong, int>)Proc(instance, "vkWaitForFences");
        vkResetFences = (delegate* unmanaged<nint, uint, ulong*, int>)Proc(instance, "vkResetFences");
        vkCreateImage = (delegate* unmanaged<nint, VkImageCreateInfo*, void*, ulong*, int>)Proc(instance, "vkCreateImage");
        vkDestroyImage = (delegate* unmanaged<nint, ulong, void*, void>)Proc(instance, "vkDestroyImage");
        vkGetImageMemoryRequirements = (delegate* unmanaged<nint, ulong, VkMemoryRequirements*, void>)Proc(instance, "vkGetImageMemoryRequirements");
        vkAllocateMemory = (delegate* unmanaged<nint, VkMemoryAllocateInfo*, void*, ulong*, int>)Proc(instance, "vkAllocateMemory");
        vkFreeMemory = (delegate* unmanaged<nint, ulong, void*, void>)Proc(instance, "vkFreeMemory");
        vkBindImageMemory = (delegate* unmanaged<nint, ulong, ulong, ulong, int>)Proc(instance, "vkBindImageMemory");
        vkCreateImageView = (delegate* unmanaged<nint, VkImageViewCreateInfo*, void*, ulong*, int>)Proc(instance, "vkCreateImageView");
        vkDestroyImageView = (delegate* unmanaged<nint, ulong, void*, void>)Proc(instance, "vkDestroyImageView");
        vkCreateBuffer = (delegate* unmanaged<nint, VkBufferCreateInfo*, void*, ulong*, int>)Proc(instance, "vkCreateBuffer");
        vkDestroyBuffer = (delegate* unmanaged<nint, ulong, void*, void>)Proc(instance, "vkDestroyBuffer");
        vkGetBufferMemoryRequirements = (delegate* unmanaged<nint, ulong, VkMemoryRequirements*, void>)Proc(instance, "vkGetBufferMemoryRequirements");
        vkBindBufferMemory = (delegate* unmanaged<nint, ulong, ulong, ulong, int>)Proc(instance, "vkBindBufferMemory");
        vkMapMemory = (delegate* unmanaged<nint, ulong, ulong, ulong, uint, void**, int>)Proc(instance, "vkMapMemory");
        vkUnmapMemory = (delegate* unmanaged<nint, ulong, void>)Proc(instance, "vkUnmapMemory");
        vkCmdPipelineBarrier2 = (delegate* unmanaged<nint, VkDependencyInfo*, void>)Proc(instance, "vkCmdPipelineBarrier2");
        vkCmdCopyImageToBuffer = (delegate* unmanaged<nint, ulong, int, ulong, uint, VkBufferImageCopy*, void>)Proc(instance, "vkCmdCopyImageToBuffer");
        vkCreateVideoSessionKHR = (delegate* unmanaged<nint, VkVideoSessionCreateInfoKHR*, void*, ulong*, int>)Proc(instance, "vkCreateVideoSessionKHR");
        vkDestroyVideoSessionKHR = (delegate* unmanaged<nint, ulong, void*, void>)Proc(instance, "vkDestroyVideoSessionKHR");
        vkGetVideoSessionMemoryRequirementsKHR = (delegate* unmanaged<nint, ulong, uint*, VkVideoSessionMemoryRequirementsKHR*, int>)Proc(instance, "vkGetVideoSessionMemoryRequirementsKHR");
        vkBindVideoSessionMemoryKHR = (delegate* unmanaged<nint, ulong, uint, VkBindVideoSessionMemoryInfoKHR*, int>)Proc(instance, "vkBindVideoSessionMemoryKHR");
        vkCreateVideoSessionParametersKHR = (delegate* unmanaged<nint, VkVideoSessionParametersCreateInfoKHR*, void*, ulong*, int>)Proc(instance, "vkCreateVideoSessionParametersKHR");
        vkDestroyVideoSessionParametersKHR = (delegate* unmanaged<nint, ulong, void*, void>)Proc(instance, "vkDestroyVideoSessionParametersKHR");
        vkCmdBeginVideoCodingKHR = (delegate* unmanaged<nint, VkVideoBeginCodingInfoKHR*, void>)Proc(instance, "vkCmdBeginVideoCodingKHR");
        vkCmdEndVideoCodingKHR = (delegate* unmanaged<nint, VkVideoEndCodingInfoKHR*, void>)Proc(instance, "vkCmdEndVideoCodingKHR");
        vkCmdControlVideoCodingKHR = (delegate* unmanaged<nint, VkVideoCodingControlInfoKHR*, void>)Proc(instance, "vkCmdControlVideoCodingKHR");
        vkCmdDecodeVideoKHR = (delegate* unmanaged<nint, VkVideoDecodeInfoKHR*, void>)Proc(instance, "vkCmdDecodeVideoKHR");
        vkDeviceWaitIdle = (delegate* unmanaged<nint, int>)Proc(instance, "vkDeviceWaitIdle");
    }

    /// <summary>True when a loaded command is missing (an old loader or driver).</summary>
    public bool HasVideoCommands => vkCmdDecodeVideoKHR != null && vkCreateVideoSessionKHR != null && vkCmdPipelineBarrier2 != null && vkGetPhysicalDeviceVideoCapabilitiesKHR != null;

    private nint Proc(nint instance, string name)
    {
        var bytes = System.Text.Encoding.ASCII.GetBytes(name + "\0");
        fixed (byte* p = bytes)
        {
            return ((delegate* unmanaged<nint, byte*, nint>)_getInstanceProc)(instance, p);
        }
    }
}
