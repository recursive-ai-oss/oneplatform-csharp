using System.Runtime.InteropServices;
using System.Linq;
using System.Runtime.InteropServices.Marshalling;

namespace OnePlatform.Shell;

// The Common Item Dialog's COM interfaces (Microsoft Learn: IModalWindow, IFileDialog, IFileOpenDialog, IFileSaveDialog, IShellItem,
// IShellItemArray; shobjidl_core.h). The order of the methods is the order of the vtable, so none may be reordered or left out.
// They are source-generated, so nothing here needs reflection or built-in COM.

[GeneratedComInterface]
[Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe")]
internal partial interface IShellItem
{
    nint BindToHandler(nint bindContext, in Guid handler, in Guid riid);

    IShellItem GetParent();

    nint GetDisplayName(uint sigdn);

    uint GetAttributes(uint mask);

    int Compare(IShellItem other, uint hint);
}

[GeneratedComInterface]
[Guid("b63ea76d-1f85-456f-a19c-48159efa858b")]
internal partial interface IShellItemArray
{
    nint BindToHandler(nint bindContext, in Guid handler, in Guid riid);

    nint GetPropertyStore(int flags, in Guid riid);

    nint GetPropertyDescriptionList(nint key, in Guid riid);

    uint GetAttributes(int flags, uint mask);

    uint GetCount();

    IShellItem GetItemAt(uint index);

    nint EnumItems();
}

[GeneratedComInterface]
[Guid("b4db1657-70d7-485e-8e3e-6fcb5a5c1802")]
internal partial interface IModalWindow
{
    [PreserveSig]
    int Show(nint owner);
}

[GeneratedComInterface]
[Guid("42f85136-db7e-439c-85f1-e4075d135fc8")]
internal partial interface IFileDialog : IModalWindow
{
    void SetFileTypes(uint count, nint specs);

    void SetFileTypeIndex(uint index);

    uint GetFileTypeIndex();

    uint Advise(nint events);

    void Unadvise(uint cookie);

    void SetOptions(uint options);

    uint GetOptions();

    void SetDefaultFolder(IShellItem folder);

    void SetFolder(IShellItem folder);

    IShellItem GetFolder();

    IShellItem GetCurrentSelection();

    void SetFileName([MarshalAs(UnmanagedType.LPWStr)] string name);

    nint GetFileName();

    void SetTitle([MarshalAs(UnmanagedType.LPWStr)] string title);

    void SetOkButtonLabel([MarshalAs(UnmanagedType.LPWStr)] string text);

    void SetFileNameLabel([MarshalAs(UnmanagedType.LPWStr)] string text);

    IShellItem GetResult();

    void AddPlace(IShellItem place, uint placement);

    void SetDefaultExtension([MarshalAs(UnmanagedType.LPWStr)] string extension);

    void Close(int result);

    void SetClientGuid(in Guid guid);

    void ClearClientData();

    void SetFilter(nint filter);
}

[GeneratedComInterface]
[Guid("d57c7288-d4ad-4768-be02-9d969532d960")]
internal partial interface IFileOpenDialog : IFileDialog
{
    IShellItemArray GetResults();

    IShellItemArray GetSelectedItems();
}

[GeneratedComInterface]
[Guid("84bccd23-5fde-4cdb-aea4-af64b83d78ab")]
internal partial interface IFileSaveDialog : IFileDialog
{
    void SetSaveAsItem(IShellItem item);

    void SetProperties(nint store);

    void SetCollectedProperties(nint list, int appendDefault);

    nint GetProperties();

    void ApplyProperties(IShellItem item, nint store, nint hwnd, nint sink);
}

/// <summary>Runs the Common Item Dialog. The dialog's own message loop runs while it is open, so the app's windows keep painting.</summary>
internal static class WindowsFileDialogs
{
    private static readonly Guid ClsidFileOpenDialog = new("DC1C5A9C-E88A-4dde-A5A1-60F82A20AEF7");
    private static readonly Guid ClsidFileSaveDialog = new("C0B4E2F3-BA21-4773-8DBA-335EC946EB8B");
    private static readonly Guid IidFileOpenDialog = new("d57c7288-d4ad-4768-be02-9d969532d960");
    private static readonly Guid IidFileSaveDialog = new("84bccd23-5fde-4cdb-aea4-af64b83d78ab");
    private static readonly Guid IidShellItem = new("43826d1e-e718-42ee-bc55-a1e261c37bfe");
    private static readonly StrategyBasedComWrappers Wrappers = new();

    // FILEOPENDIALOGOPTIONS (Microsoft Learn): FOS_OVERWRITEPROMPT, FOS_PICKFOLDERS, FOS_FORCEFILESYSTEM, FOS_ALLOWMULTISELECT,
    // FOS_PATHMUSTEXIST, FOS_FILEMUSTEXIST.
    private const uint OverwritePrompt = 0x2, PickFolders = 0x20, ForceFileSystem = 0x40, AllowMultiselect = 0x200, PathMustExist = 0x800, FileMustExist = 0x1000;
    private const uint SigdnFileSysPath = 0x80058000;
    private const int HResultCancelled = unchecked((int)0x800704C7);
    private const uint CoinitApartmentThreaded = 2, ClsctxInprocServer = 1;

    /// <summary>The owner window from the <c>win32:&lt;hex handle&gt;</c> form <see cref="FileChooserOptions.ParentWindow"/> takes on Windows, or 0.</summary>
    /// <exception cref="ShellUnavailableException">The text is some other form.</exception>
    public static nint ParseOwner(string? parent)
    {
        if (string.IsNullOrEmpty(parent))
        {
            return 0;
        }

        if (parent.StartsWith("win32:", StringComparison.OrdinalIgnoreCase)
            && long.TryParse(parent.AsSpan(6), System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out var handle))
        {
            return (nint)handle;
        }

        throw new ShellUnavailableException("File dialogs", $"ParentWindow '{parent}' is not a Windows window; use win32:<hex window handle>, which is Window.NativeHandle.Window in hex");
    }

    /// <summary>
    /// Creates both dialogs through the generated COM wrappers, sets options on each and reads them back, without showing anything. It is
    /// what the NativeAOT smoke app runs to prove the COM interop survives trimming and ahead-of-time compilation.
    /// </summary>
    internal static bool SelfCheck()
    {
        _ = ShellNative.CoInitializeEx(0, CoinitApartmentThreaded);
        foreach (var save in new[] { false, true })
        {
            if (ShellNative.CoCreateInstance(save ? ClsidFileSaveDialog : ClsidFileOpenDialog, 0, ClsctxInprocServer, save ? IidFileSaveDialog : IidFileOpenDialog, out var raw) < 0 || raw == 0)
            {
                return false;
            }

            var dialog = (IFileDialog)Wrappers.GetOrCreateObjectForComInstance(raw, CreateObjectFlags.UniqueInstance);
            // A save dialog cannot pick folders, and Windows says so with E_INVALIDARG.
            var wanted = save ? ForceFileSystem | OverwritePrompt : ForceFileSystem | PickFolders;
            dialog.SetOptions(wanted);
            dialog.SetTitle("check");
            if ((dialog.GetOptions() & wanted) != wanted || (save ? dialog is not IFileSaveDialog : dialog is not IFileOpenDialog))
            {
                return false;
            }
        }

        return true;
    }

    public static FileChooserResult Run(FileChooserOptions o, bool save, bool folder)
    {
        ArgumentNullException.ThrowIfNull(o);
        var owner = ParseOwner(o.ParentWindow);
        _ = ShellNative.CoInitializeEx(0, CoinitApartmentThreaded); // S_FALSE or "already another mode" both leave the thread usable

        var hr = ShellNative.CoCreateInstance(save ? ClsidFileSaveDialog : ClsidFileOpenDialog, 0, ClsctxInprocServer, save ? IidFileSaveDialog : IidFileOpenDialog, out var raw);
        if (hr < 0 || raw == 0)
        {
            throw new ShellUnavailableException("File dialogs", $"Windows could not create the Common Item Dialog (error 0x{hr:X8})");
        }

        var dialog = (IFileDialog)Wrappers.GetOrCreateObjectForComInstance(raw, CreateObjectFlags.UniqueInstance);
        var filterMemory = new List<nint>();
        try
        {
            var options = dialog.GetOptions() | ForceFileSystem | PathMustExist;
            if (folder)
            {
                options |= PickFolders;
            }

            if (save)
            {
                options |= OverwritePrompt;
            }
            else
            {
                options |= FileMustExist;
                if (o.Multiple)
                {
                    options |= AllowMultiselect;
                }
            }

            dialog.SetOptions(options);
            if (o.Title is { Length: > 0 } title)
            {
                dialog.SetTitle(title);
            }

            if (o.AcceptLabel is { Length: > 0 } accept)
            {
                dialog.SetOkButtonLabel(accept);
            }

            if (save && o.CurrentName is { Length: > 0 } name)
            {
                dialog.SetFileName(name);
            }

            if (StartFolder(o.CurrentFolder) is { } folderItem)
            {
                // SetFolder, not SetDefaultFolder: the default is used only when the user has no recent folder for this application.
                dialog.SetFolder(folderItem);
            }

            if (!folder && o.Filters.Count > 0)
            {
                SetFilters(dialog, o, filterMemory, save);
            }

            hr = dialog.Show(owner);
            if (hr == HResultCancelled)
            {
                return new FileChooserResult(true, []);
            }

            if (hr < 0)
            {
                throw new ShellUnavailableException("File dialogs", $"the dialog failed (error 0x{hr:X8})");
            }

            var paths = new List<string>();
            if (dialog is IFileOpenDialog open && !save)
            {
                var results = open.GetResults();
                var count = results.GetCount();
                for (uint i = 0; i < count; i++)
                {
                    paths.Add(PathOf(results.GetItemAt(i)));
                }
            }
            else
            {
                paths.Add(PathOf(dialog.GetResult()));
            }

            return new FileChooserResult(false, paths.Select(p => new Uri(p).AbsoluteUri).ToArray());
        }
        finally
        {
            foreach (var m in filterMemory)
            {
                Marshal.FreeHGlobal(m);
            }
        }
    }

    // The shell parses a path with the Windows separator only; an app that builds "dir/sub" would otherwise get no start folder at all.
    // A folder that does not exist (or cannot be parsed) leaves the dialog where Windows would put it.
    private static IShellItem? StartFolder(string? folder)
    {
        if (string.IsNullOrEmpty(folder))
        {
            return null;
        }

        string full;
        try
        {
            full = Path.GetFullPath(folder);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }

        if (ShellNative.SHCreateItemFromParsingName(full, 0, IidShellItem, out var item) < 0 || item == 0)
        {
            return null;
        }

        return (IShellItem)Wrappers.GetOrCreateObjectForComInstance(item, CreateObjectFlags.UniqueInstance);
    }

    private static string PathOf(IShellItem item)
    {
        var text = item.GetDisplayName(SigdnFileSysPath);
        try
        {
            return Marshal.PtrToStringUni(text) ?? "";
        }
        finally
        {
            ShellNative.CoTaskMemFree(text);
        }
    }

    // COMDLG_FILTERSPEC is two wide-string pointers: the name shown and the patterns separated by semicolons. Filters that only name MIME
    // types have no Windows meaning, so they match every file.
    private static void SetFilters(IFileDialog dialog, FileChooserOptions o, List<nint> memory, bool save)
    {
        var specs = Marshal.AllocHGlobal(o.Filters.Count * 2 * nint.Size);
        memory.Add(specs);
        for (var i = 0; i < o.Filters.Count; i++)
        {
            var f = o.Filters[i];
            var pattern = f.Globs.Count > 0 ? string.Join(';', f.Globs) : "*.*";
            var n = Marshal.StringToHGlobalUni(f.Name);
            var p = Marshal.StringToHGlobalUni(pattern);
            memory.Add(n);
            memory.Add(p);
            Marshal.WriteIntPtr(specs, i * 2 * nint.Size, n);
            Marshal.WriteIntPtr(specs, (i * 2 + 1) * nint.Size, p);
        }

        dialog.SetFileTypes((uint)o.Filters.Count, specs);
        var current = o.CurrentFilter is null ? 0 : Math.Max(0, o.Filters.ToList().IndexOf(o.CurrentFilter));
        dialog.SetFileTypeIndex((uint)current + 1); // one-based
        if (save && o.Filters[current].Globs.FirstOrDefault(g => g.StartsWith("*.", StringComparison.Ordinal) && g.IndexOfAny(['*', '?'], 2) < 0) is { } glob)
        {
            dialog.SetDefaultExtension(glob[2..]);
        }
    }
}
