using Android.Content;
using Android.Content.PM;
using Android.Database;
using Android.OS;
using Android.Provider;
using ClipRoom.Core;
using Uri = Android.Net.Uri;

namespace ClipRoom.Droid;

/// <summary>
/// Sends each screenshot the moment it is saved, while the phone is in a room and the user turned it on.
/// Android tells about new pictures in the media store; the screenshot folder says which are screenshots.
/// </summary>
static class Screenshots
{
    static readonly Handler main = new(Looper.MainLooper!);
    static readonly object gate = new();
    static Watcher? watcher;

    public static string Needed => OperatingSystem.IsAndroidVersionAtLeast(33)
        ? Android.Manifest.Permission.ReadMediaImages : Android.Manifest.Permission.ReadExternalStorage;

    /// <summary>Android 14 can give access to chosen photos only, which leaves out every new screenshot.</summary>
    public static bool Allowed(Context context) => context.CheckSelfPermission(Needed) == Permission.Granted;

    public static bool Wanted => Hub.Session.SendScreenshots;

    /// <summary>Watches when wanted, allowed and in a room; stops otherwise. Safe to call often.</summary>
    public static void Update(Context context)
    {
        var on = Hub.InRoom && Wanted && Allowed(context) && ClipService.IsRunning;
        lock (gate)
        {
            if (on == watcher is not null) return;
            var resolver = context.ApplicationContext!.ContentResolver!;
            if (on)
            {
                watcher = new Watcher(context.ApplicationContext!);
                resolver.RegisterContentObserver(MediaStore.Images.Media.ExternalContentUri!, true, watcher);
            }
            else
            {
                resolver.UnregisterContentObserver(watcher!);
                watcher = null;
            }
        }
    }

    sealed class Watcher(Context app) : ContentObserver(main)
    {
        /// <summary>Seconds since 1970, as the media store counts: only what is newer than turning on.</summary>
        readonly long since = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 2;
        readonly HashSet<long> sent = [];
        bool looking, again;

        // A screenshot causes several changes (added, then finished): they are looked at once, a moment later.
        public override void OnChange(bool selfChange, Uri? uri)
        {
            if (looking) { again = true; return; }
            looking = true;
            main.PostDelayed(() => Task.Run(Look), 400);
        }

        void Look()
        {
            try
            {
                foreach (var id in New())
                {
                    var picture = Pictures.Read(app, ContentUris.WithAppendedId(MediaStore.Images.Media.ExternalContentUri!, id));
                    if (picture is null) continue;
                    lock (sent) sent.Add(id);
                    var done = Hub.Session.Copied(picture);
                    // The room shares one clipboard, and this phone is part of it.
                    main.Post(() => Hub.Put(picture));
                    if (done) Hub.Say(Hub.Session.Node.Members.Count is var n and > 0 ? $"스크린샷을 기기 {n}대로 보냈습니다" : "다른 기기가 연결되면 스크린샷을 보냅니다");
                }
            }
            catch (Exception e) when (e is Java.Lang.Exception or IOException) { /* the next screenshot tries again */ }
            finally
            {
                main.Post(() =>
                {
                    looking = false;
                    if (again) { again = false; OnChange(false, null); }
                });
            }
        }

        List<long> New()
        {
            string[] columns = [IBaseColumns.Id, MediaStore.IMediaColumns.RelativePath, MediaStore.IMediaColumns.DisplayName];
            var where = $"{MediaStore.IMediaColumns.DateAdded} >= ? AND {MediaStore.IMediaColumns.IsPending} = 0";
            List<long> found = [];
            using var rows = app.ContentResolver!.Query(MediaStore.Images.Media.ExternalContentUri!, columns, where, [since.ToString()], $"{MediaStore.IMediaColumns.DateAdded} DESC");
            if (rows is null) return found;
            while (rows.MoveToNext() && found.Count < 5)
            {
                var id = rows.GetLong(0);
                lock (sent) if (sent.Contains(id)) continue;
                // Samsung keeps them in DCIM/Screenshots, most others in Pictures/Screenshots.
                var folder = rows.GetString(1) ?? "";
                var name = rows.GetString(2) ?? "";
                if (folder.Contains("Screenshot", StringComparison.OrdinalIgnoreCase) || name.StartsWith("Screenshot", StringComparison.OrdinalIgnoreCase))
                    found.Add(id);
            }
            found.Reverse();
            return found;
        }
    }
}
