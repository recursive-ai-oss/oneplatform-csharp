#!/usr/bin/env python3
"""Writes the blittable C# declarations of the Vulkan structures and constants that the Linux video decoder uses.

Input: the Khronos registry files vk.xml and video.xml (the Vulkan specification's machine-readable form, shipped by the
vulkan-headers and vulkan-registry packages). Output: two C# files under src/OnePlatform.Media/Linux. Run it again after
changing ROOTS or CONSTANTS below; the output is committed.

    python3 tools/VulkanGen/vkgen.py /usr/share/vulkan/registry
"""
import re
import sys
import xml.etree.ElementTree as ET
from pathlib import Path

# The structures the decoder fills in or reads back. Their member types are pulled in automatically.
ROOTS = """
VkApplicationInfo VkInstanceCreateInfo VkPhysicalDeviceProperties VkPhysicalDeviceMemoryProperties
VkQueueFamilyProperties2 VkQueueFamilyVideoPropertiesKHR VkDeviceQueueCreateInfo VkDeviceCreateInfo
VkPhysicalDeviceVulkan13Features VkPhysicalDeviceFeatures2
VkVideoProfileInfoKHR VkVideoDecodeH264ProfileInfoKHR VkVideoDecodeH265ProfileInfoKHR VkVideoDecodeAV1ProfileInfoKHR VkVideoProfileListInfoKHR
VkVideoCapabilitiesKHR VkVideoDecodeCapabilitiesKHR VkVideoDecodeH264CapabilitiesKHR VkVideoDecodeH265CapabilitiesKHR VkVideoDecodeAV1CapabilitiesKHR
VkPhysicalDeviceVideoFormatInfoKHR VkVideoFormatPropertiesKHR
VkVideoSessionCreateInfoKHR VkVideoSessionMemoryRequirementsKHR VkBindVideoSessionMemoryInfoKHR
VkVideoSessionParametersCreateInfoKHR VkVideoDecodeH264SessionParametersCreateInfoKHR VkVideoDecodeH264SessionParametersAddInfoKHR
VkVideoBeginCodingInfoKHR VkVideoEndCodingInfoKHR VkVideoCodingControlInfoKHR VkVideoReferenceSlotInfoKHR VkVideoPictureResourceInfoKHR
VkVideoDecodeInfoKHR VkVideoDecodeH264PictureInfoKHR VkVideoDecodeH264DpbSlotInfoKHR
StdVideoH264SequenceParameterSet StdVideoH264PictureParameterSet StdVideoH264ScalingLists StdVideoH264SequenceParameterSetVui
StdVideoDecodeH264PictureInfo StdVideoDecodeH264ReferenceInfo
VkImageCreateInfo VkImageViewCreateInfo VkBufferCreateInfo VkMemoryAllocateInfo VkMemoryRequirements VkBufferImageCopy
VkImageMemoryBarrier2 VkDependencyInfo VkCommandPoolCreateInfo VkCommandBufferAllocateInfo VkCommandBufferBeginInfo
VkSubmitInfo VkFenceCreateInfo VkSubresourceLayout VkImageSubresourceRange VkImageFormatProperties2 VkPhysicalDeviceImageFormatInfo2
VkQueryPoolCreateInfo VkQueryPoolVideoEncodeFeedbackCreateInfoKHR
VkVideoDecodeH265SessionParametersCreateInfoKHR VkVideoDecodeH265SessionParametersAddInfoKHR VkVideoDecodeH265PictureInfoKHR VkVideoDecodeH265DpbSlotInfoKHR
StdVideoH265VideoParameterSet StdVideoH265SequenceParameterSet StdVideoH265PictureParameterSet StdVideoH265ScalingLists StdVideoH265ShortTermRefPicSet
StdVideoH265LongTermRefPicsSps StdVideoH265ProfileTierLevel StdVideoH265DecPicBufMgr StdVideoDecodeH265PictureInfo StdVideoDecodeH265ReferenceInfo
VkVideoDecodeAV1SessionParametersCreateInfoKHR VkVideoDecodeAV1PictureInfoKHR VkVideoDecodeAV1DpbSlotInfoKHR
StdVideoAV1SequenceHeader StdVideoDecodeAV1PictureInfo StdVideoDecodeAV1ReferenceInfo
VkVideoDecodeVP9ProfileInfoKHR VkVideoDecodeVP9CapabilitiesKHR VkVideoDecodeVP9PictureInfoKHR StdVideoDecodeVP9PictureInfo
""".split()

# Constants the decoder uses, by their registry names.
CONSTANTS_PREFIXES = """
VK_IMAGE_LAYOUT_VIDEO_ VK_IMAGE_LAYOUT_UNDEFINED VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL VK_IMAGE_LAYOUT_GENERAL
VK_VIDEO_CODEC_OPERATION_ VK_VIDEO_CHROMA_SUBSAMPLING_ VK_VIDEO_COMPONENT_BIT_DEPTH_ VK_VIDEO_CAPABILITY_ VK_VIDEO_DECODE_CAPABILITY_
VK_VIDEO_DECODE_H264_PICTURE_LAYOUT_ VK_VIDEO_SESSION_CREATE_ VK_VIDEO_CODING_CONTROL_ VK_VIDEO_DECODE_USAGE_
VK_QUEUE_ VK_IMAGE_USAGE_ VK_BUFFER_USAGE_ VK_MEMORY_PROPERTY_ VK_IMAGE_ASPECT_ VK_IMAGE_TYPE_ VK_IMAGE_TILING_ VK_SAMPLE_COUNT_1_BIT
VK_SHARING_MODE_ VK_FORMAT_G8_B8R8_2PLANE_420_UNORM VK_FORMAT_UNDEFINED VK_PIPELINE_STAGE_2_VIDEO_DECODE_BIT_KHR VK_PIPELINE_STAGE_2_COPY_BIT
VK_PIPELINE_STAGE_2_ALL_COMMANDS_BIT VK_PIPELINE_STAGE_2_NONE VK_ACCESS_2_VIDEO_DECODE_ VK_ACCESS_2_TRANSFER_ VK_ACCESS_2_NONE VK_ACCESS_2_MEMORY_
VK_COMMAND_POOL_CREATE_ VK_COMMAND_BUFFER_LEVEL_ VK_COMMAND_BUFFER_USAGE_ VK_SUCCESS VK_NOT_READY VK_TIMEOUT VK_INCOMPLETE VK_ERROR_ VK_QUEUE_FAMILY_IGNORED
VK_WHOLE_SIZE VK_IMAGE_VIEW_TYPE_2D VK_IMAGE_CREATE_ VK_API_VERSION_1_3 VK_PHYSICAL_DEVICE_TYPE_ VK_FENCE_CREATE_ VK_IMAGE_VIEW_CREATE_ VK_COMPONENT_SWIZZLE_IDENTITY
STD_VIDEO_H264_PROFILE_IDC_ STD_VIDEO_H264_LEVEL_IDC_ STD_VIDEO_H264_CHROMA_FORMAT_IDC_ STD_VIDEO_H264_POC_TYPE_ STD_VIDEO_H264_SLICE_TYPE_ STD_VIDEO_H264_NON_VCL_
STD_VIDEO_H264_SCALING_LIST_ STD_VIDEO_H264_MAX_
STD_VIDEO_H265_ STD_VIDEO_DECODE_H265_ STD_VIDEO_AV1_ STD_VIDEO_DECODE_AV1_ VK_VIDEO_DECODE_AV1_ VK_VIDEO_DECODE_H265_ STD_VIDEO_VP9_ VK_MAX_VIDEO_VP9_REFERENCES_PER_FRAME_KHR
VK_KHR_VIDEO_QUEUE_EXTENSION_NAME VK_KHR_VIDEO_DECODE_QUEUE_EXTENSION_NAME VK_KHR_VIDEO_DECODE_H264_EXTENSION_NAME VK_KHR_VIDEO_DECODE_H265_EXTENSION_NAME
VK_KHR_VIDEO_DECODE_AV1_EXTENSION_NAME VK_KHR_VIDEO_DECODE_VP9_EXTENSION_NAME VK_KHR_SYNCHRONIZATION_2_EXTENSION_NAME
""".split()

PRIMS = {
    "uint8_t": "byte", "int8_t": "sbyte", "uint16_t": "ushort", "int16_t": "short", "uint32_t": "uint", "int32_t": "int",
    "uint64_t": "ulong", "int64_t": "long", "float": "float", "double": "double", "char": "byte", "size_t": "nuint",
    "void": "void", "int": "int", "VkBool32": "uint", "VkDeviceSize": "ulong", "VkDeviceAddress": "ulong", "VkFlags": "uint",
    "VkFlags64": "ulong", "VkSampleMask": "uint", "VkDeviceAddressRange": "ulong",
}


def main(reg: Path, out: Path) -> None:
    vk = ET.parse(reg / "vk.xml").getroot()
    video = ET.parse(reg / "video.xml").getroot()
    structs = {}
    types = {}      # name -> C# primitive for typedef-like types
    aliases = {}
    consts = {}     # name -> (value expression, kind)
    for root in (video, vk):
        for t in root.iter("type"):
            cat = t.get("category")
            name = t.get("name") or (t.findtext("name") or "")
            if t.get("alias"):
                aliases[t.get("name")] = t.get("alias")
                continue
            if cat == "struct":
                structs[name] = t
            elif cat == "handle":
                types[name] = "nint" if "VK_DEFINE_HANDLE" in "".join(t.itertext()) and "NON_DISPATCHABLE" not in "".join(t.itertext()) else "ulong"
            elif cat == "bitmask":
                base = t.findtext("type") or "VkFlags"
                types[name] = "ulong" if base == "VkFlags64" else "uint"
            elif cat == "enum":
                types[name] = "int"
        for e in root.iter("enums"):
            if e.get("type") == "bitmask" and e.get("bitwidth") == "64":
                types[e.get("name")] = "ulong"
            for c in e.findall("enum"):
                consts[c.get("name")] = c
    ext_number = {}
    for ext in vk.iter("extension"):
        ext_number[ext.get("name")] = ext.get("number")
    # Values added to enums by features and extensions.
    extra = {}
    for scope in list(vk.iter("extension")) + list(vk.iter("feature")):
        number = scope.get("number")
        for r in scope.iter("require"):
            for c in r.findall("enum"):
                if c.get("alias") or c.get("extends") or c.get("value") or c.get("bitpos"):
                    extra[c.get("name")] = (c, number)
    api = {}
    for e in vk.iter("enums"):
        if e.get("name") == "API Constants":
            for c in e.findall("enum"):
                api[c.get("name")] = c.get("value") or ""
    for e in video.iter("enums"):
        if e.get("name") in (None, "") or e.get("type") is None:
            for c in e.findall("enum"):
                api[c.get("name")] = c.get("value") or ""

    for root in (video, vk):
        for c in root.iter("enum"):
            if c.get("name") and c.get("value") and not c.get("extends"):
                api.setdefault(c.get("name"), c.get("value"))

    def value_of(c, number=None, depth=0):
        if c.get("value") is not None:
            return c.get("value")
        if c.get("bitpos") is not None:
            return str(1 << int(c.get("bitpos")))
        if c.get("offset") is not None:
            num = int(c.get("extnumber") or number)
            v = 1000000000 + (num - 1) * 1000 + int(c.get("offset"))
            return str(-v if c.get("dir") == "-" else v)
        if c.get("alias"):
            tgt = c.get("alias")
            if tgt in consts:
                return value_of(consts[tgt], None, depth + 1)
            if tgt in extra:
                return value_of(extra[tgt][0], extra[tgt][1], depth + 1)
        raise KeyError(c.get("name"))

    resolved = {}
    for name, c in consts.items():
        try:
            resolved[name] = (value_of(c), c)
        except KeyError:
            pass
    for name, (c, number) in extra.items():
        try:
            resolved[name] = (value_of(c, number), c)
        except KeyError:
            pass

    def canon(n):
        while n in aliases:
            n = aliases[n]
        return n

    def cs_type(n):
        n = canon(n)
        if n in PRIMS:
            return PRIMS[n]
        if n in types:
            return types[n]
        if n in structs:
            return n
        if n.startswith("Vk") and n.endswith(("FlagBits", "Flags")):
            return "uint"
        if n.startswith(("Vk", "StdVideo")) and n not in structs:
            return "int"  # an enum
        raise KeyError(n)

    need = []
    seen = set()
    arrays = {}

    def visit(n):
        n = canon(n)
        if n in seen or n not in structs:
            return
        seen.add(n)
        for m in structs[n].findall("member"):
            ty = m.findtext("type")
            if ty:
                visit(ty)
        need.append(n)

    for r in ROOTS:
        visit(r)

    def dim_value(s):
        s = s.strip()
        if s.isdigit():
            return int(s)
        return int(resolved.get(s, (api.get(s, "0"), None))[0].replace("U", "").replace("(", "").replace(")", "") or 0)

    lines = ["// <auto-generated>", "// From the Vulkan registry (vk.xml, video.xml) by tools/VulkanGen/vkgen.py. Do not edit.", "// </auto-generated>",
             "#pragma warning disable", "using System.CodeDom.Compiler;", "using System.Runtime.CompilerServices;", "using System.Runtime.InteropServices;", "",
             "namespace OnePlatform.Media.Linux;", ""]
    inline = {}
    body = []
    stypes = set()
    for n in need:
        st = structs[n]
        members = st.findall("member")
        fields = []
        bitfields = []
        for m in members:
            text = "".join(x for x in m.itertext() if x is not None)
            for cmt in m.findall("comment"):
                text = text.replace("".join(cmt.itertext()), "")
            text = " ".join(text.split())
            mm = re.match(r"^(?:const\s+)?(?:struct\s+)?(\w+)\s*(\*+)?\s*(?:const\b\s*)?(\*+)?\s*(\w+)\s*((?:\[[^\]]+\])*)\s*(?::\s*(\d+))?$", text)
            if not mm:
                raise SystemExit(f"cannot parse member of {n}: {text}")
            ty, p1, p2, name, dims, bits = mm.groups()
            stars = (p1 or "") + (p2 or "")
            if bits:
                bitfields.append((name, int(bits)))
                continue
            # A C# keyword-safe name.
            if name in ("object", "event", "params", "ref", "string", "base", "checked", "lock", "fixed", "operator"):
                name = "@" + name
            ct = cs_type(ty)
            if stars:
                t = ct if ct != "void" else "void"
                if canon(ty) in structs or ct == "void" or ct in ("byte", "uint", "int", "ulong", "float", "long", "short", "ushort", "sbyte", "nint", "double", "nuint"):
                    pass
                ct = t + stars
                fields.append(f"    public {ct} {name};")
            elif dims:
                ds = [dim_value(d) for d in re.findall(r"\[([^\]]+)\]", dims)]
                total = 1
                for d in ds:
                    total *= d
                if ct in ("byte", "sbyte", "short", "ushort", "int", "uint", "long", "ulong", "float", "double"):
                    fields.append(f"    public fixed {ct} {name}[{total}];")
                else:
                    key = (ct, total)
                    an = f"Array{total}_{ct.replace('.', '_')}"
                    inline[key] = an
                    fields.append(f"    public {an} {name};")
            else:
                fields.append(f"    public {ct} {name};")
        decl = [f"[GeneratedCode(\"vkgen\", \"1\")]", "[StructLayout(LayoutKind.Sequential)]", f"internal unsafe struct {n}", "{"]
        if bitfields:
            decl.append("    public uint bits;")
            shift = 0
            for bn, w in bitfields:
                mask = (1 << w) - 1
                if w == 1:
                    decl.append(f"    public bool {bn} {{ readonly get => ((bits >> {shift}) & 1) != 0; set => bits = value ? bits | {1 << shift}u : bits & ~{1 << shift}u; }}")
                else:
                    decl.append(f"    public uint {bn} {{ readonly get => (bits >> {shift}) & {mask}u; set => bits = (bits & ~({mask}u << {shift})) | ((value & {mask}u) << {shift}); }}")
                shift += w
        decl += fields
        stype = None
        for m in members:
            if m.get("values") and m.findtext("name") == "sType":
                stype = m.get("values")
        if stype:
            stypes.add(stype)
            decl.append(f"    public static {n} Init() => new() {{ sType = Vk.{stype} }};")
        decl.append("}")
        decl.append("")
        body += decl
    for (ct, total), an in sorted(inline.items(), key=lambda kv: kv[1]):
        lines += [f"[InlineArray({total})]", f"internal struct {an}", "{", f"    private {ct} _e0;", "}", ""]
    lines += body
    (out / "VulkanTypes.g.cs").write_text("\n".join(lines) + "\n")

    # Constants.
    out_c = ["// <auto-generated>", "// From the Vulkan registry by tools/VulkanGen/vkgen.py. Do not edit.", "// </auto-generated>", "#pragma warning disable", "",
             "namespace OnePlatform.Media.Linux;", "", "internal static class Vk", "{"]
    emitted = set()
    for name in sorted(resolved):
        if name not in stypes and not any(name.startswith(p) if p.endswith("_") else name == p or name.startswith(p + "_") for p in CONSTANTS_PREFIXES):
            continue
        val, c = resolved[name]
        if name in emitted or val.startswith('"'):
            if val.startswith('"') and name not in emitted:
                out_c.append(f"    public const string {name} = {val};")
                emitted.add(name)
            continue
        emitted.add(name)
        v = val.replace("ULL", "UL").replace("(~0U)", "0xFFFFFFFFu").replace("(~0ULL)", "0xFFFFFFFFFFFFFFFFUL").replace("(~0U-1)", "0xFFFFFFFEu").replace("(~0U-2)", "0xFFFFFFFDu")
        if re.fullmatch(r"-?\d+", v):
            n = int(v)
            if n > 0x7FFFFFFF:
                out_c.append(f"    public const ulong {name} = {n}UL;")
            else:
                out_c.append(f"    public const int {name} = {n};")
        elif re.fullmatch(r"0x[0-9A-Fa-f]+[uU]?", v):
            out_c.append(f"    public const uint {name} = {v.rstrip('uU')}u;")
        elif re.fullmatch(r"0x[0-9A-Fa-f]+(UL)", v):
            out_c.append(f"    public const ulong {name} = {v};")
        elif v.startswith("VK_MAKE_API_VERSION"):
            nums = [int(x) for x in re.findall(r"\d+", v)]
            out_c.append(f"    public const uint {name} = {(nums[0] << 29) | (nums[1] << 22) | (nums[2] << 12) | nums[3]}u;")
        else:
            out_c.append(f"    // {name} = {v}: not a plain number")
    out_c += ["}", ""]
    (out / "VulkanConstants.g.cs").write_text("\n".join(out_c) + "\n")


if __name__ == "__main__":
    reg = Path(sys.argv[1] if len(sys.argv) > 1 else "/usr/share/vulkan/registry")
    out = Path(__file__).resolve().parents[2] / "src" / "OnePlatform.Media" / "Linux"
    out.mkdir(parents=True, exist_ok=True)
    main(reg, out)
