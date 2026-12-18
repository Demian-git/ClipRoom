using System.Diagnostics;
using System.Runtime.InteropServices;
using ClipRoom.Core;

namespace ClipRoom.Desktop;

/// <summary>Files from Explorer, and the folder they arrive in.</summary>
static class FileDrop
{
    const int MaxFiles = 100_000;

    /// <summary>Files as they are, folders with everything inside. Links to elsewhere are left out, so a loop cannot run forever.</summary>
    public static List<OutgoingFile> Collect(IEnumerable<string> paths)
    {
        List<OutgoingFile> files = [];
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true, IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.System | FileAttributes.ReparsePoint,
        };
        foreach (var path in paths)
        {
            if (File.Exists(path)) files.Add(Outgoing(path, Path.GetFileName(path)));
            else if (Directory.Exists(path))
            {
                var top = new DirectoryInfo(path).Name;
                foreach (var f in new DirectoryInfo(path).EnumerateFiles("*", options))
                {
                    files.Add(Outgoing(f.FullName, top + "/" + Path.GetRelativePath(path, f.FullName).Replace('\\', '/')));
                    if (files.Count >= MaxFiles) return files;
                }
            }
        }
        return files;
    }

    static OutgoingFile Outgoing(string path, string name) =>
        new(name, new FileInfo(path).Length, () => new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, useAsync: true));

    public static string DefaultFolder()
    {
        if (OperatingSystem.IsWindows() && SHGetKnownFolderPath(new Guid("374DE290-123F-4565-9164-39C4925E467B"), 0, 0, out var at) == 0)
        {
            try { return Marshal.PtrToStringUni(at)!; }
            finally { Marshal.FreeCoTaskMem(at); }
        }
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
    }

    [DllImport("shell32.dll")]
    static extern int SHGetKnownFolderPath([MarshalAs(UnmanagedType.LPStruct)] Guid id, uint flags, nint token, out nint path);

    /// <summary>Opens Explorer with this file selected, or the folder itself.</summary>
    public static void Reveal(string path)
    {
        try
        {
            if (OperatingSystem.IsWindows())
                // Explorer reads its own command line: the quotes go around the path only.
                Process.Start(new ProcessStartInfo("explorer.exe", File.Exists(path) ? $"/select,\"{path}\"" : $"\"{path}\""));
            else
                Process.Start(new ProcessStartInfo("xdg-open") { ArgumentList = { File.Exists(path) ? Path.GetDirectoryName(path)! : path } });
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { }
    }
}
