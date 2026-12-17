using System.Runtime.Versioning;
using Microsoft.Win32;

namespace ClipRoom.Desktop;

/// <summary>Start with Windows, for this user only.</summary>
[SupportedOSPlatform("windows")]
static class Startup
{
    const string Key = @"Software\Microsoft\Windows\CurrentVersion\Run", Name = "ClipRoom";
    public const string TrayArgument = "--tray";

    public static bool IsOn
    {
        get { using var key = Registry.CurrentUser.OpenSubKey(Key); return key?.GetValue(Name) is not null; }
    }

    public static void Set(bool on)
    {
        using var key = Registry.CurrentUser.CreateSubKey(Key);
        if (on) key.SetValue(Name, $"\"{Environment.ProcessPath}\" {TrayArgument}");
        else key.DeleteValue(Name, throwOnMissingValue: false);
    }
}
