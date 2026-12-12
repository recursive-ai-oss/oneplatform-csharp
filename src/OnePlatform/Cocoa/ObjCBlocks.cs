// What the macOS desktop services need beyond the window backend: file URLs, the frameworks AppKit and UserNotifications keep in separate
// libraries, and the blocks those frameworks take as completion handlers. All of it is the system's own API.
using System.Runtime.InteropServices;

namespace OnePlatform.Cocoa;

internal static unsafe partial class ObjC
{
    /// <summary>Loads the frameworks the desktop services look classes up in. UserNotifications and UniformTypeIdentifiers are optional: a class that is missing reads as 0.</summary>
    public static void LoadShellFrameworks()
    {
        LoadFrameworks();
        foreach (var f in new[] { "UserNotifications", "UniformTypeIdentifiers" })
        {
            NativeLibrary.TryLoad($"/System/Library/Frameworks/{f}.framework/{f}", out _);
        }
    }

    /// <summary>An autoreleased file URL.</summary>
    public static nint NSUrl(string path) => Msg.Obj(Class("NSURL"), Sel("fileURLWithPath:"), NSString(path));

    /// <summary>An autoreleased NSArray of the given objects.</summary>
    public static nint NSArray(IReadOnlyList<nint> items)
    {
        var buffer = new nint[Math.Max(items.Count, 1)];
        for (var i = 0; i < items.Count; i++)
        {
            buffer[i] = items[i];
        }

        fixed (nint* p = buffer)
        {
            return Msg.Obj(Class("NSArray"), Sel("arrayWithObjects:count:"), (nint)p, (nuint)items.Count);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BlockLiteral
    {
        public nint Isa;
        public int Flags;
        public int Reserved;
        public nint Invoke;
        public nint Descriptor;
        public nint Context;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BlockDescriptor
    {
        public nuint Reserved;
        public nuint Size;
    }

    private const int BlockIsGlobal = 1 << 28;

    /// <summary>
    /// Makes a block with no captured variables that calls <paramref name="invoke"/> (an <c>[UnmanagedCallersOnly]</c> function whose first
    /// argument is the block). It is a "global" block, which the runtime never copies or frees, so the memory is kept for the process's
    /// life; <paramref name="context"/> is stored in it for the function to read with <see cref="BlockContext"/>.
    /// </summary>
    public static nint MakeBlock(nint invoke, nint context)
    {
        var block = (BlockLiteral*)NativeMemory.AllocZeroed((nuint)sizeof(BlockLiteral));
        var descriptor = (BlockDescriptor*)NativeMemory.AllocZeroed((nuint)sizeof(BlockDescriptor));
        descriptor->Size = (nuint)sizeof(BlockLiteral);
        block->Isa = NativeLibrary.GetExport(NativeLibrary.Load("/usr/lib/libSystem.dylib"), "_NSConcreteGlobalBlock");
        block->Flags = BlockIsGlobal;
        block->Invoke = invoke;
        block->Descriptor = (nint)descriptor;
        block->Context = context;
        return (nint)block;
    }

    /// <summary>The context a block was made with.</summary>
    public static nint BlockContext(nint block) => ((BlockLiteral*)block)->Context;

    [LibraryImport("/usr/lib/libSystem.B.dylib", EntryPoint = "_Block_copy")]
    private static partial nint BlockCopyNative(nint block);

    [LibraryImport("/usr/lib/libSystem.B.dylib", EntryPoint = "_Block_release")]
    private static partial void BlockReleaseNative(nint block);

    /// <summary>Moves a block the system passed to a callback to the heap, so it can be called after the callback returns (a block argument is only valid for the call until copied). Pair with <see cref="ReleaseBlock"/>.</summary>
    public static nint CopyBlock(nint block) => block == 0 ? 0 : BlockCopyNative(block);

    /// <summary>Releases a block made by <see cref="CopyBlock"/>.</summary>
    public static void ReleaseBlock(nint block)
    {
        if (block != 0)
        {
            BlockReleaseNative(block);
        }
    }

    /// <summary>Calls a block that takes one pointer-sized argument and returns nothing (the handlers UserNotifications passes).</summary>
    public static void CallBlock(nint block, nint arg)
    {
        if (block != 0)
        {
            ((delegate* unmanaged<nint, nint, void>)((BlockLiteral*)block)->Invoke)(block, arg);
        }
    }
}
