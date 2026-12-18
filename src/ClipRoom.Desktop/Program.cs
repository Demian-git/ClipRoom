using Avalonia;

namespace ClipRoom.Desktop;

static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        SelfUpdate.Finish(args);
        if (OperatingSystem.IsWindows())
        {
            if (args.Contains(Install.RemoveArgument)) { Install.Remove(); return; }
            if (Install.Moved(args)) return;
        }
        // A second start only brings the running window forward.
        using var show = OperatingSystem.IsWindows() ? new EventWaitHandle(false, EventResetMode.AutoReset, "ClipRoom.Show", out var first) : Solo(out first);
        if (!first) { show?.Set(); return; }
        App.ShowSignal = show;
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    static EventWaitHandle? Solo(out bool first) { first = true; return null; }

    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>().UsePlatformDetect();
}
