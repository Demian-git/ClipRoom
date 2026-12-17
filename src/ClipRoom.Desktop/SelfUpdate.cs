using System.Diagnostics;
using ClipRoom.Core;

namespace ClipRoom.Desktop;

/// <summary>Replaces the running ClipRoom.exe. Windows lets a running program be renamed, though not overwritten.</summary>
static class SelfUpdate
{
    public const string AfterArgument = "--after";

    static string Old(string exe) => exe + ".old";

    public static async Task InstallAsync(Updater updater, Update update, Action<int> percent)
    {
        var exe = Environment.ProcessPath ?? throw new InvalidOperationException("실행 파일을 찾지 못했습니다.");
        if (!OperatingSystem.IsWindows() || !exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) throw new PlatformNotSupportedException("Windows에서만 됩니다.");
        var fresh = exe + ".new";
        await updater.DownloadAsync(update, fresh, percent);
        File.Delete(Old(exe));
        File.Move(exe, Old(exe));
        try { File.Move(fresh, exe); }
        catch { File.Move(Old(exe), exe); throw; }
        // The new one waits until this one is gone, as only one may run.
        Process.Start(new ProcessStartInfo(exe, [AfterArgument, Environment.ProcessId.ToString()]) { UseShellExecute = false });
    }

    /// <summary>At start: wait for the version that started this one, then remove its file.</summary>
    public static void Finish(string[] args)
    {
        var at = Array.IndexOf(args, AfterArgument);
        if (at >= 0 && at + 1 < args.Length && int.TryParse(args[at + 1], out var id))
            try { using var before = Process.GetProcessById(id); before.WaitForExit(10_000); } catch (ArgumentException) { /* already gone */ }
        if (Environment.ProcessPath is { } exe)
            try { File.Delete(Old(exe)); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* next time */ }
    }
}
