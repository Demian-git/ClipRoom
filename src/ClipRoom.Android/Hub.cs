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
        var multicast = ((Android.Net.Wifi.WifiManager)app.GetSystemService(Context.WifiService)!).CreateMulticastLock("cliproom")!;
        multicast.SetReferenceCounted(false);
        multicast.Acquire();

        var name = Settings.Global.GetString(app.ContentResolver, "device_name") ?? Build.Model ?? "Android";
        Session = new ClipSession(System.IO.Path.Combine(app.FilesDir!.AbsolutePath, "state.json"), "android", name);
        Session.Apply += clip => main.Post(() => { if (Session.IsLatest(clip)) Put(clip.Content); });

        Session.Evicted += () =>
        {
            ClipService.Stop(app);
            Say($"“{Session.EvictedFrom}” 방에서 내보내졌습니다");
        };
        Session.WatchForUpdates(Updater);
        watch = new WatchNetwork();
        ((ConnectivityManager)app.GetSystemService(Context.ConnectivityService)!).RegisterDefaultNetworkCallback(watch);
    }

    sealed class WatchNetwork : ConnectivityManager.NetworkCallback
    {
        long? last;

        public override void OnAvailable(Network network)
        {
            var changed = last is not null && last != network.NetworkHandle;
            last = network.NetworkHandle;
            if (changed) Session.Node.Reconnect(); else Session.Node.Hurry();
        }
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

    /// <summary>Downloads the new version and hands it to Android, which asks before installing and checks the app's signature.</summary>
    public static async Task InstallAsync(Activity screen, Update update, Action<int> percent)
    {
        var file = new Java.IO.File(Directory.CreateDirectory(System.IO.Path.Combine(app.CacheDir!.AbsolutePath, "update")).FullName, "ClipRoom.apk");
        await Task.Run(() => Updater.DownloadAsync(update, file.AbsolutePath, percent));
        screen.StartActivity(new Intent(Intent.ActionView)
            .SetDataAndType(Files.UriFor(app, file), "application/vnd.android.package-archive")!
            .AddFlags(ActivityFlags.GrantReadUriPermission));
    }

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
    public static void Send(ClipContent content)
    {
        var sent = Session.Copied(content);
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
