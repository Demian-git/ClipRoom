using Android.Content;
using Android.Net;
using Android.OS;
using Android.Provider;
using Android.Runtime;
using ClipRoom.Core;
using Uri = Android.Net.Uri;

namespace ClipRoom.Droid;

[Application]
public class App(IntPtr handle, JniHandleOwnership transfer) : Application(handle, transfer)
{
    public override void OnCreate()
    {
        base.OnCreate();
        Hub.Start(this);
    }
}

/// <summary>The one session of this process, shared by the screen, the service and the small send screens.</summary>
static class Hub
{
    /// <summary>Marks clips this app put on the clipboard, so that they are not sent back.</summary>
    const string Label = "ClipRoom";

    static readonly Handler main = new(Looper.MainLooper!);
    static Context app = null!;
    static ClipboardManager clipboard = null!;
    static WatchNetwork? watch;
    /// <summary>
    /// Kept here, as the garbage collector gives a lock back that nothing refers to: the phone then no longer hears what
    /// the others announce, a while after the app started.
    /// </summary>
    static Android.Net.Wifi.WifiManager.MulticastLock? multicast;
    static long lastRead;
    /// <summary>What was copied before entering a room stays private.</summary>
    static DateTimeOffset enteredAt = DateTimeOffset.MinValue;

    public static ClipSession Session { get; private set; } = null!;
    public static Updater Updater { get; } = new("ClipRoom.apk");
    /// <summary>The main screen is visible, so guests need no notification.</summary>
    public static bool OnScreen { get; set; }
    public static bool InRoom => Session.Node.Room is not null;

    public static void Start(Context context)
    {
        app = context;
        clipboard = (ClipboardManager)app.GetSystemService(Context.ClipboardService)!;
        // Without this lock phones drop broadcast packets to save power.
        multicast = ((Android.Net.Wifi.WifiManager)app.GetSystemService(Context.WifiService)!).CreateMulticastLock("cliproom")!;
        multicast.SetReferenceCounted(false);
        multicast.Acquire();

        var name = Settings.Global.GetString(app.ContentResolver, "device_name") ?? Build.Model ?? "Android";
        ClipContent.LookAt = Pictures.Look;
        Session = new ClipSession(System.IO.Path.Combine(app.FilesDir!.AbsolutePath, "state.json"), "android", name,
            // Two phones are where neither may hear the other: a PC hears announcements, or calls every address itself.
            options => options with { Sweep = true, SweepSparingly = true });
        Session.Apply += clip => main.Post(() => { if (Session.IsLatest(clip)) Put(clip.Content); });

        Session.Evicted += () =>
        {
            ClipService.Stop(app);
            Say($"“{Session.EvictedFrom}” 방에서 내보내졌습니다");
        };
#if !PLAY
        Session.WatchForUpdates(Updater);
#endif
        Session.Node.FileSaver = new DownloadsSaver(app);
        Session.Node.MembershipChanged += UpdateShortcuts;
        UpdateShortcuts();
        var networks = (ConnectivityManager)app.GetSystemService(Context.ConnectivityService)!;
        watch = new WatchNetwork();
        // The networks the others can be on, whichever one the phone uses for the internet at the moment.
        var local = new NetworkRequest.Builder().AddTransportType(TransportType.Wifi)!.AddTransportType(TransportType.Ethernet)!.Build()!;
        networks.RegisterNetworkCallback(local, watch);
    }

    /// <summary>
    /// A phone moves to another access point, loses the Wi-Fi for a moment, or uses mobile data beside it. Connections
    /// that still work through all that are left alone.
    /// </summary>
    sealed class WatchNetwork : ConnectivityManager.NetworkCallback
    {
        readonly Dictionary<long, string> addresses = [];

        /// <summary>Also called when it appears, and for every detail: only the addresses matter.</summary>
        public override void OnLinkPropertiesChanged(Network network, LinkProperties properties)
        {
            var now = string.Join(", ", properties.LinkAddresses?.Select(a => a.Address).OfType<Java.Net.Inet4Address>().Select(a => a.HostAddress) ?? []);
            lock (addresses)
            {
                if (now.Length == 0 || addresses.TryGetValue(network.NetworkHandle, out var before) && before == now) return;
                addresses[network.NetworkHandle] = now;
            }
            Session.Node.NetworkChanged($"와이파이 연결됨 {now}");
        }

        public override void OnLost(Network network)
        {
            lock (addresses) if (!addresses.Remove(network.NetworkHandle)) return;
            Session.Node.NetworkChanged("와이파이 끊김");
        }
    }

    static string shortcutsFor = "";

    static void UpdateShortcuts()
    {
        var membership = Session.Node.Membership;
        var key = string.Join('|', membership?.Known.Select(k => $"{k.Id}{k.Name}{k.Platform}") ?? []);
        lock (main)
        {
            if (key == shortcutsFor) return;
            shortcutsFor = key;
        }
        Sharing.UpdateShortcuts(app, membership, Session.Node.DeviceId);
    }

    public static void Entered()
    {
        enteredAt = DateTimeOffset.Now;
        ClipService.Run(app);
    }

    public static void Leave()
    {
        Session.Leave();
        ClipService.Stop(app);
    }

    public static void Say(string text) => main.Post(() => Toast.MakeText(app, text, ToastLength.Short)!.Show());

    // ---- Clipboard ----

    /// <summary>Writing is allowed at any time, also from the background.</summary>
    public static void Put(ClipContent content)
    {
        ClipData data;
        if (content.Kind == ClipKind.Text) data = ClipData.NewPlainText(Label, content.Text)!;
        else
        {
            var folder = Directory.CreateDirectory(System.IO.Path.Combine(app.CacheDir!.AbsolutePath, "clips"));
            // A few are kept, as the app that is pasting may still be reading the last one.
            foreach (var old in folder.GetFiles().OrderByDescending(f => f.LastWriteTimeUtc).Skip(3)) old.Delete();
            var file = new Java.IO.File(folder.FullName, $"{Guid.NewGuid():N}.{(content.IsJpeg ? "jpg" : "png")}");
            File.WriteAllBytes(file.AbsolutePath, content.Data);
            data = ClipData.NewUri(app.ContentResolver, Label, Files.UriFor(app, file))!;
        }
        try { clipboard.PrimaryClip = data; }
        catch (Java.Lang.RuntimeException) { Say("클립보드에 넣기에는 너무 큽니다"); }
    }

    public enum Why { Noticed, Asked }

    /// <summary>
    /// Sends what is on the clipboard. Android only lets the app with the focus read it, so call this
    /// from a focused window. Noticed: the user did not ask, so old, marked and own clips are skipped.
    /// </summary>
    public static void SendClipboard(Why why)
    {
        if (!InRoom) return;
        // The description comes without Android's "pasted from your clipboard" message: look at it first.
        if (why == Why.Noticed && (clipboard.PrimaryClipDescription is not { } first || first.Label == Label || first.Timestamp == lastRead)) return;
        ClipData? data;
        try { data = clipboard.PrimaryClip; } catch (Java.Lang.SecurityException) { return; }
        if (data is null || data.ItemCount == 0 || data.Description is not { } about)
        {
            if (why == Why.Asked) Say("클립보드가 비어 있습니다");
            return;
        }
        lastRead = about.Timestamp;
        DateTimeOffset? at = null;
        if (why == Why.Noticed)
        {
            if (about.Label == Label) return;
            // Password managers set this (Android 13 name, used by some on older versions too).
            if (about.Extras?.GetBoolean("android.content.extra.IS_SENSITIVE") == true) return;
            var copied = DateTimeOffset.FromUnixTimeMilliseconds(about.Timestamp);
            if (copied < enteredAt) return;
            // Copied a while ago and only seen now: whatever the room has since then is newer.
            if (DateTimeOffset.Now - copied > TimeSpan.FromSeconds(10)) at = copied;
        }
        var item = data.GetItemAt(0)!;
        Task.Run(() =>
        {
            var content = item.Uri is { } uri && Pictures.IsImage(app, uri, about) ? Pictures.Read(app, uri)
                : item.CoerceToText(app) is { Length: > 0 } text ? ClipContent.FromText(text) : null;
            if (content is null) { if (why == Why.Asked) Say("보낼 수 있는 글이나 이미지가 없습니다"); return; }
            var sent = Session.Copied(content, at);
            if (why == Why.Asked) Say(SentMessage(sent));
        });
    }

    /// <summary>Content that did not come from the clipboard: a photo, or something shared from another app.</summary>
    public static void Send(ClipContent content, bool taken = false)
    {
        var sent = Session.Copied(content, taken: taken);
        // The room shares one clipboard, and this phone is part of it.
        main.Post(() => Put(content));
        Say(SentMessage(sent));
    }

    static string SentMessage(bool sent) =>
        Session.Paused ? "일시정지 중이라 보내지 않았습니다"
        : !sent ? "이미 공유된 내용입니다"
        : Session.Node.Members.Count is var n and > 0 ? $"기기 {n}대로 보냈습니다"
        : "다른 기기가 연결되면 보냅니다";
}

[ContentProvider(["app.cliproom.files"], Name = "app.cliproom.Files", Exported = false, GrantUriPermissions = true)]
[MetaData("android.support.FILE_PROVIDER_PATHS", Resource = "@xml/files")]
public class Files : AndroidX.Core.Content.FileProvider
{
    public static Uri UriFor(Context context, Java.IO.File file) => GetUriForFile(context, "app.cliproom.files", file)!;
}
