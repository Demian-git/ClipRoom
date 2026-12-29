using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using System.Runtime.Versioning;
using Microsoft.Win32;

namespace ClipRoom.Desktop;

/// <summary>
/// "ClipRoom으로 보내기" in Explorer's right-click menu, for files and folders. Explorer hands over the whole selection in one
/// call, as a drop on an object of the running app, and starts the app when it is not running. A command line would start
/// it once for every file. The Windows share window itself lists only apps with a signed package identity.
/// </summary>
[SupportedOSPlatform("windows")]
static partial class ShareMenu
{
    public const string Argument = "--share";
    const string ClassId = "{6B0E3B0C-5B0D-4C57-9A43-2B7E0C1D47A6}";
    const string Verb = @"Software\Classes\AllFilesystemObjects\shell\ClipRoom", Class = @"Software\Classes\CLSID\" + ClassId;

    public static void Register(string exe)
    {
        using (var verb = Registry.CurrentUser.CreateSubKey(Verb))
        {
            verb.SetValue("MUIVerb", "ClipRoom으로 보내기");
            verb.SetValue("Icon", $"\"{exe}\",0");
            // Without this the entry hides when many files are selected.
            verb.SetValue("MultiSelectModel", "Player");
            using var target = verb.CreateSubKey("DropTarget");
            target.SetValue("CLSID", ClassId);
        }
        using var server = Registry.CurrentUser.CreateSubKey(Class + @"\LocalServer32");
        server.SetValue(null, $"\"{exe}\" {Argument}");
    }

    public static void Unregister()
    {
        Registry.CurrentUser.DeleteSubKeyTree(Verb, throwOnMissingSubKey: false);
        Registry.CurrentUser.DeleteSubKeyTree(Class, throwOnMissingSubKey: false);
    }

    /// <summary>From now on Explorer finds this process. The calls arrive on this thread, which must run a message loop.</summary>
    public static void Listen(Action<List<string>> taken)
    {
        var factory = new StrategyBasedComWrappers().GetOrCreateComInterfaceForObject(new DropFactory(taken), CreateComInterfaceFlags.None);
        // The registration holds the factory until the process ends.
        try { Marshal.ThrowExceptionForHR(CoRegisterClassObject(new Guid(ClassId), factory, context: 4, flags: 1, out _)); }
        finally { Marshal.Release(factory); }
    }

    [LibraryImport("ole32")]
    private static partial int CoRegisterClassObject(in Guid clsid, nint factory, uint context, uint flags, out uint cookie);
}

[GeneratedComInterface, Guid("00000001-0000-0000-C000-000000000046")]
internal partial interface IClassFactory
{
    void CreateInstance(nint outer, in Guid iid, out nint instance);
    void LockServer([MarshalAs(UnmanagedType.Bool)] bool locked);
}

[GeneratedComInterface, Guid("00000122-0000-0000-C000-000000000046")]
internal partial interface IDropTarget
{
    // The point is two 32-bit numbers passed as one value.
    void DragEnter(nint data, uint keys, long point, ref uint effect);
    void DragOver(uint keys, long point, ref uint effect);
    void DragLeave();
    void Drop(nint data, uint keys, long point, ref uint effect);
}

[GeneratedComClass, SupportedOSPlatform("windows")]
internal sealed partial class DropFactory(Action<List<string>> taken) : IClassFactory
{
    public void CreateInstance(nint outer, in Guid iid, out nint instance)
    {
        if (outer != 0) throw new COMException(null, unchecked((int)0x80040110)); // CLASS_E_NOAGGREGATION
        var target = new StrategyBasedComWrappers().GetOrCreateComInterfaceForObject(new DroppedFiles(taken), CreateComInterfaceFlags.None);
        try { Marshal.ThrowExceptionForHR(Marshal.QueryInterface(target, iid, out instance)); }
        finally { Marshal.Release(target); }
    }

    public void LockServer(bool locked) { }
}

[GeneratedComClass, SupportedOSPlatform("windows")]
internal sealed unsafe partial class DroppedFiles(Action<List<string>> taken) : IDropTarget
{
    const uint Copy = 1;

    public void DragEnter(nint data, uint keys, long point, ref uint effect) => effect = Copy;
    public void DragOver(uint keys, long point, ref uint effect) => effect = Copy;
    public void DragLeave() { }

    public void Drop(nint data, uint keys, long point, ref uint effect)
    {
        effect = Copy;
        var format = new Format { Clipboard = 15 /* CF_HDROP */, Aspect = 1, Index = -1, Medium = 1 /* global memory */ };
        Medium medium;
        // IDataObject.GetData: the first method after the three of IUnknown.
        var getData = (delegate* unmanaged[Stdcall]<nint, Format*, Medium*, int>)(*(void***)data)[3];
        Marshal.ThrowExceptionForHR(getData(data, &format, &medium));
        List<string> paths;
        try { paths = WinClipboard.FilesIn(medium.Handle); }
        finally { ReleaseStgMedium(&medium); }
        if (paths.Count > 0) taken(paths);
    }

    struct Format { public ushort Clipboard; public nint Device; public uint Aspect; public int Index; public uint Medium; }
    struct Medium { public uint Kind; public nint Handle; public nint Owner; }

    [LibraryImport("ole32")]
    private static partial void ReleaseStgMedium(Medium* medium);
}
