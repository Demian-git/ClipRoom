using Android.Content;
using Android.Content.PM;
using Android.Database;
using Android.Hardware.Camera2;
using Android.OS;
using Android.Provider;
using ClipRoom.Core;
using Uri = Android.Net.Uri;

namespace ClipRoom.Droid;

/// <summary>
/// Sends each screenshot the moment it is saved, while the phone is in a room and the user turned it on.
/// Android tells about new pictures in the media store; the screenshot folder says which are screenshots.
/// The same watch catches the photos after “사진 찍어 보내기”, so nothing has to be confirmed in the camera.
/// </summary>
static class Screenshots
{
    static readonly Handler main = new(Looper.MainLooper!);
    static readonly object gate = new();
    static Watcher? watcher;
    static readonly HashSet<long> sent = [];

    public static string Needed => OperatingSystem.IsAndroidVersionAtLeast(33)
        ? Android.Manifest.Permission.ReadMediaImages : Android.Manifest.Permission.ReadExternalStorage;

    /// <summary>Android 14 can give access to chosen photos only, which leaves out every new screenshot.</summary>
    public static bool Allowed(Context context) => context.CheckSelfPermission(Needed) == Permission.Granted;

    public static bool Wanted => Hub.Session.SendScreenshots;

    // ---- “사진 찍어 보내기”: every photo is sent while the camera is open ----

    /// <summary>How long the camera may take to open, and how long after it closed a photo still counts: it is saved a
    /// moment later, and looking at a photo or changing the lens closes the camera for a while.</summary>
    const long Opening = 60_000, Closing = 30_000;
    /// <summary>Photos from then on are sent, in seconds as the media store counts.</summary>
    static long photosSince;
    /// <summary>Until when, on the clock of the phone's uptime.</summary>
    static long photosUntil;
    static Lens? lens;
    static bool Photos => SystemClock.ElapsedRealtime() < Interlocked.Read(ref photosUntil);

    /// <summary>Call this from the main thread, right before the camera is opened.</summary>
    public static void FollowCamera(Context context)
    {
        Interlocked.Exchange(ref photosSince, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        PhotosFor(context, Opening);
        if (lens is not null) return;
        lens = new Lens(context);
        ((CameraManager)context.GetSystemService(Context.CameraService)!).RegisterAvailabilityCallback(lens, main);
    }

    static void PhotosFor(Context context, long time)
    {
        Interlocked.Exchange(ref photosUntil, time == long.MaxValue ? time : SystemClock.ElapsedRealtime() + time);
        Update(context);
        if (time == long.MaxValue) return;
        main.PostDelayed(() =>
        {
            if (Photos) return;
            if (lens is { } done)
            {
                lens = null;
                ((CameraManager)context.GetSystemService(Context.CameraService)!).UnregisterAvailabilityCallback(done);
            }
            Update(context);
        }, time + 500);
    }

    /// <summary>Tells when any app opens and closes a camera. That needs no permission.</summary>
    sealed class Lens(Context app) : CameraManager.AvailabilityCallback
    {
        readonly HashSet<string> open = [];

        public override void OnCameraUnavailable(string cameraId)
        {
            open.Add(cameraId);
            PhotosFor(app, long.MaxValue);
        }

        public override void OnCameraAvailable(string cameraId)
        {
            // Also called at the start, for each camera that nobody uses.
            if (open.Remove(cameraId) && open.Count == 0) PhotosFor(app, Closing);
        }
    }

    /// <summary>Watches when wanted, allowed and in a room; stops otherwise. Safe to call often.</summary>
    public static void Update(Context context)
    {
        var on = Hub.InRoom && (Wanted || Photos) && Allowed(context) && ClipService.IsRunning;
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
                        Hub.Send(picture, taken: true);
                        continue;
                    }
                    // The room shares one clipboard, and this phone is part of it: here first, as sending takes a moment longer.
                    main.Post(() => Hub.Put(picture));
                    if (Hub.Session.Copied(picture, taken: true)) Hub.Say(Hub.Session.Node.Members.Count is var n and > 0 ? $"스크린샷을 기기 {n}대로 보냈습니다" : "다른 기기가 연결되면 스크린샷을 보냅니다");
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
            var photos = Photos ? Interlocked.Read(ref photosSince) : long.MaxValue;
            using var rows = app.ContentResolver!.Query(MediaStore.Images.Media.ExternalContentUri!, columns, where, [Math.Min(since, photos).ToString()], $"{MediaStore.IMediaColumns.DateAdded} DESC, {IBaseColumns.Id} DESC");
            if (rows is null) return found;
            while (rows.MoveToNext() && found.Count < 30)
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
            return found;
        }
    }
}
