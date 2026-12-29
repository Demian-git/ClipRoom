using System.Net.NetworkInformation;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Platform;
using Avalonia.Threading;
using ClipRoom.Core;

namespace ClipRoom.Desktop;

public partial class App : Application
{
    internal static EventWaitHandle? ShowSignal;

    ClipSession session = null!;
    WinClipboard? clipboard;
    MainWindow window = null!;
    bool refreshing, quitting;

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            ClipContent.LookAt = PictureLook.Of;
            var folder = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData, Environment.SpecialFolderOption.Create), "ClipRoom");
            session = new ClipSession(System.IO.Path.Combine(folder, "state.json"), OperatingSystem.IsWindows() ? "windows" : "desktop", Environment.MachineName,
                // Windows often takes a home Wi-Fi for public and then drops what others send first.
                options => options with { Sweep = true });
            window = new MainWindow(session, Put);
            session.Node.FileSaver = new FolderSaver(() => window.FilesFolder);
            session.Node.TransfersChanged += RefreshSoon;
            if (OperatingSystem.IsWindows())
            {
                try
                {
                    clipboard = new WinClipboard(content => session.Copied(content));
                    window.CopiedFiles = clipboard.Files;
                }
                catch (System.ComponentModel.Win32Exception) { window.ClipboardFailed = true; }
            }
            session.Apply += clip => { if (OperatingSystem.IsWindows()) clipboard?.Set(clip.Content, () => session.IsLatest(clip)); };
            session.Changed += RefreshSoon;
            // Somebody waits at the door: the window comes up, also from the tray.
            session.Node.GuestArrived += _ => Dispatcher.UIThread.Post(() =>
            {
                BringOver();
                window.ShowTop();
            });
            session.WatchForUpdates(new Updater("ClipRoom.exe"));
            window.Quit += () => { quitting = true; desktop.Shutdown(); };
            NetworkChange.NetworkAddressChanged += (_, _) => session.Node.NetworkChanged("주소가 바뀜");
            // Whoever opens the window may be waiting for a device: look for it often again.
            window.Activated += (_, _) => session.Node.Woke();

            // Closing the window leaves it running in the tray.
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            window.Closing += (_, e) =>
            {
                if (quitting || e.CloseReason is WindowCloseReason.OSShutdown or WindowCloseReason.ApplicationShutdown) return;
                e.Cancel = true;
                window.Hide();
            };
            desktop.Exit += (_, _) => { if (OperatingSystem.IsWindows()) clipboard?.Dispose(); session.Dispose(); };
            AddTray(desktop);
            window.Refresh();
            // Explorer started it for its right-click entry: the files follow, and bring the window up.
            if (OperatingSystem.IsWindows())
                try { ShareMenu.Listen(Share); }
                catch (System.Runtime.InteropServices.COMException) { /* only the entry in Explorer does not work */ }
            if (desktop.Args?.Contains("--tray") != true && desktop.Args?.Contains("--share") != true) window.Show();
            if (ShowSignal is { } signal)
                new Thread(() => { while (signal.WaitOne()) Dispatcher.UIThread.Post(Bring); }) { IsBackground = true }.Start();
        }
        base.OnFrameworkInitializationCompleted();
    }

    void Put(ClipContent content)
    {
        if (OperatingSystem.IsWindows()) clipboard?.Set(content, () => true);
    }

    void AddTray(IClassicDesktopStyleApplicationLifetime desktop)
    {
        var open = new NativeMenuItem("열기");
        var quit = new NativeMenuItem("종료");
        open.Click += (_, _) => Bring();
        quit.Click += (_, _) => { quitting = true; desktop.Shutdown(); };
        var tray = new TrayIcon
        {
            Icon = new WindowIcon(AssetLoader.Open(new Uri("avares://ClipRoom/Assets/icon.ico"))),
            ToolTipText = "ClipRoom",
            Menu = [open, new NativeMenuItemSeparator(), quit],
        };
        tray.Clicked += (_, _) => Bring();
        TrayIcon.SetIcons(this, [tray]);
    }

    void Bring()
    {
        window.Show();
        if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
        window.Activate();
        window.Refresh();
    }

    /// <summary>Windows lets only the program in front raise a window. This gets above it without staying there.</summary>
    void BringOver()
    {
        Bring();
        window.Topmost = true;
        window.Topmost = false;
    }

    /// <summary>Files picked in Explorer. It waits for the answer, so the work starts after this returns.</summary>
    void Share(List<string> paths) => Dispatcher.UIThread.Post(async () =>
    {
        BringOver();
        await window.Share(paths);
    });

    /// <summary>Events come in bursts from network threads: draw once for all of them.</summary>
    void RefreshSoon()
    {
        if (Interlocked.Exchange(ref refreshing, true)) return;
        Dispatcher.UIThread.Post(() =>
        {
            Volatile.Write(ref refreshing, false);
            if (window.IsVisible) window.Refresh();
        });
    }
}
