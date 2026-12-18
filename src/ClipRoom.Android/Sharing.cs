using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.OS;
using Android.Provider;
using Android.Webkit;
using ClipRoom.Core;
using Microsoft.Win32.SafeHandles;
using Uri = Android.Net.Uri;

namespace ClipRoom.Droid;

/// <summary>Received files go to Downloads, like those of a browser. No storage permission is needed for that.</summary>
sealed class DownloadsSaver(Context context) : IFileSaver
{
    public ISavedFile Create(Guid transfer, string path, long size)
    {
        var parts = path.Split('/');
        var values = new ContentValues();
        values.Put(MediaStore.IMediaColumns.DisplayName, parts[^1]);
        values.Put(MediaStore.IMediaColumns.MimeType, Sharing.MimeOf(parts[^1]));
        values.Put(MediaStore.IMediaColumns.RelativePath, string.Join('/', [Android.OS.Environment.DirectoryDownloads!, .. parts[..^1]]));
        // Hidden from other apps until it is whole.
        values.Put(MediaStore.IMediaColumns.IsPending, 1);
        var resolver = context.ContentResolver!;
        var uri = resolver.Insert(MediaStore.Downloads.ExternalContentUri, values) ?? throw new IOException("다운로드 폴더에 만들 수 없습니다");
        try { return new Pending(resolver, uri, resolver.OpenOutputStream(uri, "w") ?? throw new IOException("다운로드 폴더에 쓸 수 없습니다")); }
        catch { resolver.Delete(uri, null, null); throw; }
    }

    sealed class Pending(ContentResolver resolver, Uri uri, Stream stream) : ISavedFile
    {
        bool kept;

        public Stream Stream => stream;

        public string Commit()
        {
            stream.Dispose();
            var values = new ContentValues();
            values.Put(MediaStore.IMediaColumns.IsPending, 0);
            resolver.Update(uri, values, null, null);
            kept = true;
            return uri.ToString()!;
        }

        public void Dispose()
        {
            stream.Dispose();
            if (!kept) try { resolver.Delete(uri, null, null); } catch (Java.Lang.Exception) { }
        }
    }
}

static class Sharing
{
    const string Prefix = "device:", Category = "app.cliproom.category.DEVICE";

    public static string MimeOf(string name)
    {
        var ext = System.IO.Path.GetExtension(name).TrimStart('.').ToLowerInvariant();
        return ext.Length > 0 && MimeTypeMap.Singleton!.GetMimeTypeFromExtension(ext) is { } mime ? mime : "application/octet-stream";
    }

    /// <summary>
    /// The devices of the room as share targets, so that they show at the top of the share sheet. Only when the list
    /// itself changes: Android limits how often an app in the background may do this.
    /// </summary>
    public static void UpdateShortcuts(Context context, Membership? membership, Guid me)
    {
        var manager = (ShortcutManager)context.GetSystemService(Java.Lang.Class.FromType(typeof(ShortcutManager)))!;
        var known = membership?.Known.Where(k => k.Id != me).Take(Math.Max(1, manager.MaxShortcutCountPerActivity)).ToList() ?? [];
        try
        {
            if (known.Count == 0) { manager.RemoveAllDynamicShortcuts(); return; }
            var shortcuts = known.Select(k =>
            {
                var shortcut = new ShortcutInfo.Builder(context, Prefix + k.Id)
                    .SetShortLabel(k.Name)!
                    .SetLongLabel($"{k.Name}(으)로 보내기")!
                    .SetIcon(Icon.CreateWithAdaptiveBitmap(Badge(context, k.Platform == "android" ? Resource.Drawable.ic_phone : Resource.Drawable.ic_window)))!
                    .SetIntent(new Intent(context, typeof(ShareActivity)).SetAction(Intent.ActionDefault)!)!
                    .SetCategories([Category])!;
                if (OperatingSystem.IsAndroidVersionAtLeast(30)) shortcut.SetLongLived(true);
                return shortcut.Build()!;
            }).ToList();
            manager.SetDynamicShortcuts(shortcuts);
        }
        catch (Java.Lang.IllegalStateException) { /* rate limited; the next change tries again */ }
    }

    /// <summary>The device icon on the app's dark ground, as Android masks it into a circle.</summary>
    static Bitmap Badge(Context context, int icon)
    {
        var size = (int)(108 * context.Resources!.DisplayMetrics!.Density);
        var bitmap = Bitmap.CreateBitmap(size, size, Bitmap.Config.Argb8888!)!;
        var canvas = new Canvas(bitmap);
        canvas.DrawColor(new Color(context.GetColor(Resource.Color.surface3)));
        var glyph = context.GetDrawable(icon)!.Mutate()!;
        glyph.SetTint(context.GetColor(Resource.Color.primary));
        var inset = size * 3 / 10;
        glyph.SetBounds(inset, inset, size - inset, size - inset);
        glyph.Draw(canvas);
        return bitmap;
    }

    public static Guid? TargetOf(Intent? intent) =>
        intent?.GetStringExtra(Intent.ExtraShortcutId) is { } id && id.StartsWith(Prefix) && Guid.TryParse(id[Prefix.Length..], out var device) ? device : null;

    /// <summary>
    /// Opens what another app shares, at once: its permission to read ends with the screen that received it, an
    /// open file does not. Sizes must be known before sending; what has none is copied first.
    /// </summary>
    public static List<OutgoingFile> Open(Context context, IEnumerable<Uri> uris)
    {
        var resolver = context.ContentResolver!;
        List<OutgoingFile> files = [];
        foreach (var uri in uris)
        {
            try
            {
                string? name = null;
                long size = -1;
                using (var info = resolver.Query(uri, [IOpenableColumns.DisplayName, IOpenableColumns.Size], null, null, null))
                    if (info?.MoveToFirst() == true)
                    {
                        if (!info.IsNull(0)) name = info.GetString(0);
                        if (!info.IsNull(1)) size = info.GetLong(1);
                    }
                name = FileNames.Clean(name ?? uri.LastPathSegment)?.Replace('/', '_') ?? "파일";
                var descriptor = resolver.OpenFileDescriptor(uri, "r") ?? throw new IOException();
                if (size < 0) size = descriptor.StatSize;
                if (size < 0)
                {
                    var copy = new Java.IO.File(Directory.CreateDirectory(System.IO.Path.Combine(context.CacheDir!.AbsolutePath, "share")).FullName, Guid.NewGuid().ToString("N"));
                    using (var from = Stream(descriptor)) using (var to = File.Create(copy.AbsolutePath)) from.CopyTo(to);
                    size = copy.Length();
                    files.Add(new OutgoingFile(name, size, () => new FileStream(copy.AbsolutePath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.DeleteOnClose)));
                    continue;
                }
                files.Add(new OutgoingFile(name, size, () => Stream(descriptor)));
            }
            catch (Exception e) when (e is IOException or Java.Lang.Exception) { /* not readable: left out */ }
        }
        return files;
    }

    static FileStream Stream(ParcelFileDescriptor descriptor) => new(new SafeFileHandle(descriptor.DetachFd(), ownsHandle: true), FileAccess.Read, 1 << 16);

    /// <summary>Shows a received file, or Downloads when there are several.</summary>
    public static Intent OpenIntent(Transfer transfer)
    {
        if (transfer.Saved is [var one] && Uri.Parse(one) is { } uri)
            return Intent.CreateChooser(new Intent(Intent.ActionView).SetDataAndType(uri, Sharing.MimeOf(transfer.Name))!.AddFlags(ActivityFlags.GrantReadUriPermission), (string?)null)!
                .AddFlags(ActivityFlags.NewTask | ActivityFlags.GrantReadUriPermission);
        return new Intent(DownloadManager.ActionViewDownloads).AddFlags(ActivityFlags.NewTask);
    }
}

/// <summary>"Send to a device" in the share sheet of any app, or straight to one device from its shortcut there.</summary>
[Activity(Name = "app.cliproom.ShareActivity", Theme = "@style/Invisible", Label = "@string/send_files", Exported = true, ExcludeFromRecents = true, TaskAffinity = "",
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.ScreenLayout | ConfigChanges.SmallestScreenSize | ConfigChanges.UiMode)]
[IntentFilter([Intent.ActionSend, Intent.ActionSendMultiple], Categories = [Intent.CategoryDefault], DataMimeType = "*/*")]
public class ShareActivity : Activity
{
    protected override void OnCreate(Bundle? state)
    {
        base.OnCreate(state);
        // Recreated: the files it held are gone with the old one.
        if (state is not null) { Finish(); return; }
        if (!Hub.InRoom)
        {
            Hub.Say("먼저 방에 들어가 주세요");
            StartActivity(new Intent(this, typeof(MainActivity)).AddFlags(ActivityFlags.NewTask));
            Finish();
            return;
        }
        ClipService.Run(this);
        var uris = Streams(Intent!);
        if (uris.Count == 0)
        {
            if (Intent!.GetStringExtra(Intent.ExtraText) is { Length: > 0 } text) Hub.Send(ClipContent.FromText(text));
            else Hub.Say("보낼 파일이 없습니다");
            Finish();
            return;
        }
        var target = Sharing.TargetOf(Intent);
        Task.Run(() =>
        {
            var files = Sharing.Open(this, uris);
            RunOnUiThread(() => Choose(files, target));
        });
    }

    static List<Uri> Streams(Intent intent)
    {
#pragma warning disable CA1422 // the typed variants are broken on Android 13
        IEnumerable<Uri> all = intent.Action == Intent.ActionSendMultiple
            ? intent.GetParcelableArrayListExtra(Intent.ExtraStream)?.Cast<Uri>() ?? []
            : intent.GetParcelableExtra(Intent.ExtraStream) is Uri one ? [one] : [];
#pragma warning restore CA1422
        // Only what the other app grants: never a path into this app's own storage, which can also be written "0@app.cliproom.files".
        return [.. all.Where(u => u is { Scheme: "content", Authority: { } owner } && !owner.EndsWith("app.cliproom.files", StringComparison.OrdinalIgnoreCase))];
    }

    void Choose(List<OutgoingFile> files, Guid? target)
    {
        if (IsFinishing) return;
        if (files.Count == 0) { Hub.Say("파일을 읽지 못했습니다"); Finish(); return; }
        var devices = Hub.Session.Node.Devices;
        var ready = devices.Where(d => d.Connected && d.TakesFiles).ToList();
        if (target is { } id) { Send(files, devices.FirstOrDefault(d => d.Id == id) ?? new RoomDevice(id, "그 기기", "", false)); return; }
        if (ready.Count == 1) { Send(files, ready[0]); return; }
        if (ready.Count == 0)
        {
            Hub.Say(devices.Any(d => d.Connected) ? "연결된 기기가 옛 버전이라 파일을 받지 못합니다. 그 기기의 ClipRoom을 업데이트해 주세요" : "연결된 기기가 없습니다");
            Finish();
            return;
        }
        new AlertDialog.Builder(this, Android.Resource.Style.ThemeMaterialDialogAlert)
            .SetTitle(files.Count == 1 ? $"{files[0].Path} 보내기" : $"파일 {files.Count}개 보내기")!
            .SetItems(ready.Select(d => d.Name).ToArray(), (_, e) => Send(files, ready[e.Which]))!
            .SetNegativeButton("취소", (_, _) => { })!
            .SetOnDismissListener(new Dismissed(Finish))!
            .Show();
    }

    void Send(List<OutgoingFile> files, RoomDevice device)
    {
        Hub.Say(Hub.Session.Node.SendFiles(device.Id, files) is null
            ? $"{device.Name}이(가) 연결되어 있지 않거나 옛 버전입니다"
            : $"{device.Name}(으)로 보내는 중입니다");
        Finish();
    }

    sealed class Dismissed(Action then) : Java.Lang.Object, IDialogInterfaceOnDismissListener
    {
        public void OnDismiss(IDialogInterface? dialog) => then();
    }
}
