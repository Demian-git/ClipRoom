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
/// The same watch catches the one photo that “사진 찍어 보내기” waits for, so nothing has to be confirmed in the camera.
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

    /// <summary>The next photo is waited for no longer than this: later ones are the user's own business.</summary>
    static readonly TimeSpan PhotoWait = TimeSpan.FromMinutes(2);
    /// <summary>Since when a photo is waited for, as the media store counts; 0 when none is.</summary>
    static long photoSince;
    static DateTimeOffset photoUntil;
    static bool PhotoAwaited => Interlocked.Read(ref photoSince) != 0 && DateTimeOffset.UtcNow < photoUntil;

    /// <summary>Sends the next photo the camera saves, and only that one.</summary>
    public static void AwaitPhoto(Context context)
    {
        photoUntil = DateTimeOffset.UtcNow + PhotoWait;
        Interlocked.Exchange(ref photoSince, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        Update(context);
        main.PostDelayed(() => Update(context), (long)PhotoWait.TotalMilliseconds + 1000);
    }

    /// <summary>Watches when wanted, allowed and in a room; stops otherwise. Safe to call often.</summary>
    public static void Update(Context context)
    {
        var on = Hub.InRoom && (Wanted || PhotoAwaited) && Allowed(context) && ClipService.IsRunning;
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
            main.PostDelayed(() => Task.Run(Look), 150);
        }

        void Look()
        {
            try
            {
                foreach (var (id, photo) in New())
                {
                    var uri = ContentUris.WithAppendedId(MediaStore.Images.Media.ExternalContentUri!, id);
                    var picture = photo ? Pictures.ReadPhoto(app, uri) : Pictures.Read(app, uri);
                    if (picture is null) continue;
                    lock (sent) sent.Add(id);
                    if (photo)
                    {
                        Interlocked.Exchange(ref photoSince, 0);
                        Hub.Send(picture);
                        main.Post(() => Update(app));
                        continue;
                    }
                    // The room shares one clipboard, and this phone is part of it: here first, as sending takes a moment longer.
                    main.Post(() => Hub.Put(picture));
                    if (Hub.Session.Copied(picture)) Hub.Say(Hub.Session.Node.Members.Count is var n and > 0 ? $"스크린샷을 기기 {n}대로 보냈습니다" : "다른 기기가 연결되면 스크린샷을 보냅니다");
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

        List<(long Id, bool Photo)> New()
        {
            string[] columns = [IBaseColumns.Id, MediaStore.IMediaColumns.RelativePath, MediaStore.IMediaColumns.DisplayName, MediaStore.IMediaColumns.DateAdded];
            var where = $"{MediaStore.IMediaColumns.DateAdded} >= ? AND {MediaStore.IMediaColumns.IsPending} = 0";
            List<(long Id, bool Photo)> found = [];
            var photos = PhotoAwaited ? Interlocked.Read(ref photoSince) : long.MaxValue;
            using var rows = app.ContentResolver!.Query(MediaStore.Images.Media.ExternalContentUri!, columns, where, [Math.Min(since, photos).ToString()], $"{MediaStore.IMediaColumns.DateAdded} DESC");
            if (rows is null) return found;
            while (rows.MoveToNext() && found.Count < 5)
            {
                var id = rows.GetLong(0);
                lock (sent) if (sent.Contains(id)) continue;
                // Samsung keeps them in DCIM/Screenshots, most others in Pictures/Screenshots.
                var folder = rows.GetString(1) ?? "";
                var name = rows.GetString(2) ?? "";
                var shot = folder.Contains("Screenshot", StringComparison.OrdinalIgnoreCase) || name.StartsWith("Screenshot", StringComparison.OrdinalIgnoreCase);
                if (shot ? Wanted && rows.GetLong(3) >= since : folder.StartsWith("DCIM/", StringComparison.OrdinalIgnoreCase) && rows.GetLong(3) >= photos)
                    found.Add((id, !shot));
            }
            found.Reverse();
            // Of several photos only the first is the one that was asked for.
            if (found.FindIndex(f => f.Photo) is var one and >= 0) found = [.. found.Where((f, i) => !f.Photo || i == one)];
            return found;
        }
    }
}
