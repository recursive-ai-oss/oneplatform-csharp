using System.Runtime.InteropServices;
using OnePlatform.Media.Linux;

namespace OnePlatform.Media.Tests;

/// <summary>
/// Opens media and asks about codecs on several threads for the first time in the process while another thread does what a window's
/// renderer does: sets the loader's environment, makes a Vulkan instance and destroys it. A race between the first hardware-decode probe and
/// the loader's other users shows as a crash of the whole process, so the check is that the process finishes. The probe's answer is
/// cached for the process, so a useful run is a fresh process: run this class repeatedly.
/// </summary>
public class VulkanProbeStressTests
{
    private static string Data(string name) => Path.Combine(AppContext.BaseDirectory, "testdata", name);

    [Fact]
    public unsafe void TheFirstProbeAlongsideAnotherLoaderUserNeverCrashes()
    {
        if (!OperatingSystem.IsLinux() || VulkanApi.TryLoad() is not { } api)
        {
            Assert.Skip("no Vulkan loader here");
            return;
        }

        // The loader exports the instance commands, so the drawer needs no instance to find vkDestroyInstance.
        if (!NativeLibrary.TryLoad("libvulkan.so.1", out var lib) || !NativeLibrary.TryGetExport(lib, "vkDestroyInstance", out var destroyPtr))
        {
            Assert.Skip("no Vulkan loader here");
            return;
        }

        var restricted = Directory.Exists("/usr/share/vulkan/icd.d") ? Directory.GetFiles("/usr/share/vulkan/icd.d", "nvidia*.json").FirstOrDefault() : null;
        var destroy = (delegate* unmanaged<nint, void*, void>)destroyPtr;
        var stop = false;
        var failures = new List<Exception>();
        var drawer = new Thread(() =>
        {
            try
            {
                while (!Volatile.Read(ref stop))
                {
                    NativeEnvironment.Set("ONEPLATFORM_STRESS_PROBE", "1");
                    // A host that picks the machine's best driver sets the loader's variable around its first instance, then puts it back.
                    if (restricted is not null)
                    {
                        NativeEnvironment.Set("VK_DRIVER_FILES", restricted);
                        MakeAndDestroy(api, destroy);
                        NativeEnvironment.Set("VK_DRIVER_FILES", null);
                    }

                    MakeAndDestroy(api, destroy);
                    NativeEnvironment.Set("ONEPLATFORM_STRESS_PROBE", null);
                }
            }
            catch (Exception ex)
            {
                lock (failures)
                {
                    failures.Add(ex);
                }
            }
        });
        drawer.Start();

        var clips = new[] { "tone.mp3", "h264-baseline.mp4", "h265.mp4", "av1.mp4", "vp9.mp4" };
        var types = new[] { "video/mp4; codecs=\"avc1.64001f\"", "video/mp4; codecs=\"hvc1.1.6.L93.B0\"", "video/mp4; codecs=\"av01.0.04M.08\"", "video/webm; codecs=\"vp9\"" };
        var workers = new Thread[6];
        for (var t = 0; t < workers.Length; t++)
        {
            var id = t;
            workers[t] = new Thread(() =>
            {
                try
                {
                    for (var i = 0; i < 4; i++)
                    {
                        if (id % 2 == 0)
                        {
                            _ = MediaCapabilities.CanPlayType(types[(id + i) % types.Length]);
                        }
                        else
                        {
                            try
                            {
                                MediaReader.Open(Data(clips[(id + i) % clips.Length])).Dispose();
                            }
                            catch (MediaUnsupportedException)
                            {
                                // No hardware decode here is a valid typed answer.
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    lock (failures)
                    {
                        failures.Add(ex);
                    }
                }
            });
            workers[t].Start();
        }

        foreach (var w in workers)
        {
            w.Join();
        }

        Volatile.Write(ref stop, true);
        drawer.Join();
        Assert.Empty(failures);
    }

    [Fact]
    public void AnyDisplayAdapterOrRenderNodeMakesTheProbeAskTheLoader()
    {
        // The probe reads Linux's sysfs, whose device folders are named like 0000:00:1f.3; Windows cannot make such a name.
        Assert.SkipUnless(OperatingSystem.IsLinux(), "reads a Linux sysfs tree");
        var root = Path.Combine(Path.GetTempPath(), "oneplatform-pci-" + Guid.NewGuid().ToString("N"));
        var pci = Path.Combine(root, "pci");
        var dri = Path.Combine(root, "dri");
        try
        {
            Assert.True(VulkanVideo.HasDisplayAdapter(pci, dri), "a machine whose bus cannot be read is not ruled out");

            Directory.CreateDirectory(pci);
            Device(pci, "0000:00:1f.3", "0x8086", "0x040300");   // an audio controller is not an adapter
            Assert.False(VulkanVideo.HasDisplayAdapter(pci, dri), "no adapter");

            Directory.CreateDirectory(dri);
            File.WriteAllText(Path.Combine(dri, "card0"), "");
            Assert.False(VulkanVideo.HasDisplayAdapter(pci, dri), "a card node alone is not a render node");
            File.WriteAllText(Path.Combine(dri, "renderD128"), "");
            Assert.True(VulkanVideo.HasDisplayAdapter(pci, dri), "render node");
            File.Delete(Path.Combine(dri, "renderD128"));

            Device(pci, "0000:01:00.0", "0x10de", "0x030200");
            Assert.True(VulkanVideo.HasDisplayAdapter(pci, dri), "NVIDIA");
            Directory.Delete(Path.Combine(pci, "0000:01:00.0"), true);
            Device(pci, "0000:03:00.0", "0x1002", "0x030000");
            Assert.True(VulkanVideo.HasDisplayAdapter(pci, dri), "AMD");
            Directory.Delete(Path.Combine(pci, "0000:03:00.0"), true);
            Device(pci, "0000:00:02.0", "0x8086", "0x038000");
            Assert.True(VulkanVideo.HasDisplayAdapter(pci, dri), "Intel");
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, true);
            }
        }
    }

    private static void Device(string root, string address, string vendor, string cls)
    {
        var dir = Path.Combine(root, address);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "vendor"), vendor + "\n");
        File.WriteAllText(Path.Combine(dir, "class"), cls + "\n");
    }

    // What a renderer does at start-up: an instance, its adapters, a device on the first one, then everything torn down.
    private static unsafe void MakeAndDestroy(VulkanApi api, delegate* unmanaged<nint, void*, void> destroy)
    {
        var ici = VkInstanceCreateInfo.Init();
        nint inst;
        if (api.vkCreateInstance(&ici, null, &inst) != 0)
        {
            return;
        }

        if (Loader("vkEnumeratePhysicalDevices") is { } enumerate && Loader("vkCreateDevice") is { } create && Loader("vkDestroyDevice") is { } destroyDevice)
        {
            var list = (delegate* unmanaged<nint, uint*, nint*, int>)enumerate;
            uint count = 0;
            list(inst, &count, null);
            if (count > 8)
            {
                count = 8;
            }

            var devices = stackalloc nint[8];
            if (count > 0 && list(inst, &count, devices) >= 0)
            {
                for (var i = 0; i < count; i++)
                {
                    var priority = 1f;
                    var q = VkDeviceQueueCreateInfo.Init();
                    q.queueCount = 1;
                    q.pQueuePriorities = &priority;
                    var dci = VkDeviceCreateInfo.Init();
                    dci.queueCreateInfoCount = 1;
                    dci.pQueueCreateInfos = &q;
                    nint device;
                    if (((delegate* unmanaged<nint, VkDeviceCreateInfo*, void*, nint*, int>)create)(devices[i], &dci, null, &device) == 0)
                    {
                        ((delegate* unmanaged<nint, void*, void>)destroyDevice)(device, null);
                    }
                }
            }
        }

        destroy(inst, null);
    }

    private static nint? Loader(string name) =>
        NativeLibrary.TryLoad("libvulkan.so.1", out var lib) && NativeLibrary.TryGetExport(lib, name, out var p) ? p : null;
}
