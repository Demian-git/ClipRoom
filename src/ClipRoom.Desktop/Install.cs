using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using System.Runtime.Versioning;
using Microsoft.Win32;

namespace ClipRoom.Desktop;

/// <summary>
/// Makes the downloaded ClipRoom.exe an app: a copy in the user's programs folder, a Start menu entry, and a line in
/// Settings → Apps to remove it, and an entry in Explorer's right-click menu. All for this user only, so no administrator is asked.
/// </summary>
[SupportedOSPlatform("windows")]
static partial class Install
{
    const string Uninstall = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\ClipRoom";
    public const string RemoveArgument = "--uninstall";

    static string Folder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "ClipRoom");
    static string Exe => Path.Combine(Folder, "ClipRoom.exe");
    static string Shortcut => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "ClipRoom.lnk");

    /// <summary>True when the installed copy was started instead, and this process should end.</summary>
    public static bool Moved(string[] args)
    {
        var self = Environment.ProcessPath;
        if (self is null) return false;
        if (string.Equals(Path.GetFullPath(self), Path.GetFullPath(Exe), StringComparison.OrdinalIgnoreCase))
        {
            try { Register(); } catch (Exception e) when (e is IOException or UnauthorizedAccessException or COMException) { /* still runs */ }
            return false;
        }
        try
        {
            Directory.CreateDirectory(Folder);
            // A newer one that is already installed stays.
            if (!File.Exists(Exe) || VersionOf(Exe) < VersionOf(self)) File.Copy(self, Exe, overwrite: true);
            Process.Start(new ProcessStartInfo(Exe, args) { UseShellExecute = false });
            return true;
        }
        // The installed one is running and cannot be replaced: this one asks it to come forward, as a second start does.
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { return false; }
    }

    static Version VersionOf(string exe) =>
        Version.TryParse(FileVersionInfo.GetVersionInfo(exe).FileVersion, out var v) ? v : new Version(0, 0);

    static void Register()
    {
        MakeShortcut();
        using (var key = Registry.CurrentUser.CreateSubKey(Uninstall))
        {
            key.SetValue("DisplayName", "ClipRoom");
            key.SetValue("DisplayVersion", Core.Updater.Current.ToString());
            key.SetValue("DisplayIcon", Exe);
            key.SetValue("InstallLocation", Folder);
            key.SetValue("UninstallString", $"\"{Exe}\" {RemoveArgument}");
            key.SetValue("NoModify", 1, RegistryValueKind.DWord);
            key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
            key.SetValue("EstimatedSize", (int)(new FileInfo(Exe).Length / 1024), RegistryValueKind.DWord);
        }
        ShareMenu.Register(Exe);
        // Started with Windows from the old place: from here now.
        if (Startup.IsOn) Startup.Set(true);
    }

    /// <summary>From Settings → Apps. The room and settings stay, in case it comes back.</summary>
    public static void Remove()
    {
        var self = Environment.ProcessPath;
        foreach (var other in Process.GetProcessesByName("ClipRoom"))
            try { if (other.Id != Environment.ProcessId) { other.Kill(); other.WaitForExit(5000); } } catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        Startup.Set(false);
        try { File.Delete(Shortcut); } catch (IOException) { }
        ShareMenu.Unregister();
        Registry.CurrentUser.DeleteSubKeyTree(Uninstall, throwOnMissingSubKey: false);
        MessageBoxW(0, "ClipRoom을 지웠습니다.", "ClipRoom", 0x40);
        // A running program cannot delete its own file: a moment after this one ends, cmd does it.
        if (self is not null && string.Equals(Path.GetDirectoryName(Path.GetFullPath(self)), Path.GetFullPath(Folder), StringComparison.OrdinalIgnoreCase))
            Process.Start(new ProcessStartInfo("cmd.exe", $"/c ping -n 3 127.0.0.1 >nul & rmdir /s /q \"{Folder}\"") { UseShellExecute = false, CreateNoWindow = true });
    }

    static void MakeShortcut()
    {
        var clsid = new Guid("00021401-0000-0000-C000-000000000046");
        var iid = typeof(IShellLinkW).GUID;
        Marshal.ThrowExceptionForHR(CoCreateInstance(clsid, 0, 1, iid, out var pointer));
        try
        {
            var link = (IShellLinkW)new StrategyBasedComWrappers().GetOrCreateObjectForComInstance(pointer, CreateObjectFlags.None);
            link.SetPath(Exe);
            link.SetWorkingDirectory(Folder);
            link.SetDescription("같은 와이파이의 기기들과 클립보드와 파일을 나눕니다");
            ((IPersistFile)link).Save(Shortcut, true);
        }
        finally { Marshal.Release(pointer); }
    }

    [LibraryImport("ole32.dll")]
    private static partial int CoCreateInstance(in Guid clsid, nint outer, uint context, in Guid iid, out nint instance);

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int MessageBoxW(nint owner, string text, string caption, uint type);
}

[GeneratedComInterface(StringMarshalling = StringMarshalling.Utf16), Guid("000214F9-0000-0000-C000-000000000046")]
internal partial interface IShellLinkW
{
    // Every method in the order of the table; only the setters are used.
    void GetPath(nint file, int max, nint data, uint flags);
    void GetIDList(out nint list);
    void SetIDList(nint list);
    void GetDescription(nint name, int max);
    void SetDescription(string name);
    void GetWorkingDirectory(nint folder, int max);
    void SetWorkingDirectory(string folder);
    void GetArguments(nint arguments, int max);
    void SetArguments(string arguments);
    void GetHotkey(out ushort key);
    void SetHotkey(ushort key);
    void GetShowCmd(out int show);
    void SetShowCmd(int show);
    void GetIconLocation(nint path, int max, out int index);
    void SetIconLocation(string path, int index);
    void SetRelativePath(string path, uint reserved);
    void Resolve(nint window, uint flags);
    void SetPath(string file);
}

[GeneratedComInterface(StringMarshalling = StringMarshalling.Utf16), Guid("0000010b-0000-0000-C000-000000000046")]
internal partial interface IPersistFile
{
    void GetClassID(out Guid id);
    [PreserveSig] int IsDirty();
    void Load(string file, uint mode);
    void Save(string file, [MarshalAs(UnmanagedType.Bool)] bool remember);
    void SaveCompleted(string file);
    void GetCurFile(out nint file);
}
