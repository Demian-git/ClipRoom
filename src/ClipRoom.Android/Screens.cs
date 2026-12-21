using Android.Content;
using Android.Content.PM;
using Android.OS;
using Android.Provider;
using Android.Service.QuickSettings;
using ClipRoom.Core;
using Uri = Android.Net.Uri;

namespace ClipRoom.Droid;

/// <summary>
/// An invisible screen that sends one thing and closes: the clipboard (from the notification or the
/// tile; it needs the focus to read it), or what another app shares or has selected.
/// </summary>
[Activity(Name = "app.cliproom.SendActivity", Theme = "@style/Invisible", Label = "@string/send_text", Exported = true, ExcludeFromRecents = true, NoHistory = true, TaskAffinity = "",
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize)]
[IntentFilter([Intent.ActionSend], Categories = [Intent.CategoryDefault], DataMimeTypes = ["text/plain", "image/*"])]
[IntentFilter([Intent.ActionProcessText], Categories = [Intent.CategoryDefault], DataMimeType = "text/plain")]
public class SendActivity : Activity
{
    bool fromClipboard;

    protected override void OnCreate(Bundle? state)
    {
        base.OnCreate(state);
        if (!Hub.InRoom)
        {
            Hub.Say("먼저 방에 들어가 주세요");
            StartActivity(new Intent(this, typeof(MainActivity)).AddFlags(ActivityFlags.NewTask));
            Finish();
            return;
        }
        ClipService.Run(this);
        switch (Intent?.Action)
        {
            case Intent.ActionSend:
#pragma warning disable CA1422 // the typed variant is broken on Android 13
                var uri = Intent.GetParcelableExtra(Intent.ExtraStream) as Uri;
#pragma warning restore CA1422
                // Only what the other app grants: never a path into this app's own storage, which can also be written "0@app.cliproom.files".
                if (uri is { Scheme: "content", Authority: { } owner } && !owner.EndsWith("app.cliproom.files", StringComparison.OrdinalIgnoreCase)) SendPicture(uri);
                else if (Intent.GetStringExtra(Intent.ExtraText) is { Length: > 0 } text) Hub.Send(ClipContent.FromText(text));
                else Hub.Say("보낼 수 있는 글이나 이미지가 없습니다");
                break;
            case Intent.ActionProcessText:
                if (Intent.GetStringExtra(Intent.ExtraProcessText) is { Length: > 0 } selected) Hub.Send(ClipContent.FromText(selected));
                break;
            default:
                fromClipboard = true;
                return;
        }
        if (!IsFinishing && !waiting) Finish();
    }

    bool waiting;

    void SendPicture(Uri uri)
    {
        // The permission to read it ends with this screen.
        waiting = true;
        Task.Run(() =>
        {
            if (Pictures.Read(ApplicationContext!, uri) is { } picture) Hub.Send(picture);
            else Hub.Say("이미지를 읽지 못했습니다");
            RunOnUiThread(Finish);
        });
    }

    public override void OnWindowFocusChanged(bool hasFocus)
    {
        base.OnWindowFocusChanged(hasFocus);
        if (!hasFocus || !fromClipboard) return;
        fromClipboard = false;
        Hub.SendClipboard(Hub.Why.Asked);
        Finish();
    }
}

/// <summary>
/// Opens the camera and sends every photo the moment it is taken, until the camera is closed: they are picked up from the gallery, which needs the
/// permission to see photos. Without that the camera hands the photo over itself, after asking whether it is good.
/// Neither way needs the camera permission.
/// </summary>
[Activity(Name = "app.cliproom.CaptureActivity", Theme = "@style/Invisible", Label = "ClipRoom", Exported = false, ExcludeFromRecents = true, TaskAffinity = "",
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.UiMode)]
public class CaptureActivity : Activity
{
    // Always the same file: this screen may be recreated while the camera is open.
    Java.IO.File Photo => new(new Java.IO.File(CacheDir, "camera"), "photo.jpg");

    protected override void OnCreate(Bundle? state)
    {
        base.OnCreate(state);
        if (state is not null) return;
        if (!Hub.InRoom) { Hub.Say("먼저 방에 들어가 주세요"); Finish(); return; }
        if (Screenshots.Allowed(this)) OpenCamera(); else RequestPermissions([Screenshots.Needed], 2);
    }

    public override void OnRequestPermissionsResult(int requestCode, string[] permissions, Permission[] grantResults)
    {
        base.OnRequestPermissionsResult(requestCode, permissions, grantResults);
        if (Screenshots.Allowed(this)) OpenCamera(); else AskCamera();
    }

    void OpenCamera()
    {
        ClipService.Run(this);
        Screenshots.FollowCamera(ApplicationContext!);
        try { StartActivity(new Intent(MediaStore.IntentActionStillImageCamera).AddFlags(ActivityFlags.NewTask)); }
        catch (ActivityNotFoundException) { AskCamera(); return; }
        Finish();
    }

    void AskCamera()
    {
        Photo.ParentFile!.Mkdirs();
        Photo.Delete();
        var camera = new Intent(MediaStore.ActionImageCapture)
            .PutExtra(MediaStore.ExtraOutput, Files.UriFor(this, Photo))!
            .AddFlags(ActivityFlags.GrantWriteUriPermission | ActivityFlags.GrantReadUriPermission);
        try { StartActivityForResult(camera, 1); }
        catch (ActivityNotFoundException) { Hub.Say("카메라 앱을 찾지 못했습니다"); Finish(); }
    }

    protected override void OnActivityResult(int request, Result result, Intent? data)
    {
        base.OnActivityResult(request, result, data);
        var photo = Photo;
        if (result == Result.Ok && photo.Length() > 0)
        {
            ClipService.Run(this);
            Task.Run(() =>
            {
                var picture = Pictures.ReadPhoto(photo);
                photo.Delete();
                if (picture is null) Hub.Say("사진을 읽지 못했습니다"); else Hub.Send(picture, taken: true);
            });
        }
        Finish();
    }
}

[Service(Name = "app.cliproom.SendTile", Exported = true, Permission = "android.permission.BIND_QUICK_SETTINGS_TILE", Label = "@string/tile_send", Icon = "@drawable/ic_copy")]
[IntentFilter(["android.service.quicksettings.action.QS_TILE"])]
public class SendTile : TileService
{
    public override void OnStartListening()
    {
        if (QsTile is not { } tile) return;
        tile.State = Hub.InRoom ? TileState.Active : TileState.Inactive;
        tile.UpdateTile();
    }

    public override void OnClick()
    {
        var intent = new Intent(this, typeof(SendActivity)).AddFlags(ActivityFlags.NewTask);
        if (OperatingSystem.IsAndroidVersionAtLeast(34))
            StartActivityAndCollapse(PendingIntent.GetActivity(this, 0, intent, PendingIntentFlags.Immutable)!);
        else
#pragma warning disable CA1422
            StartActivityAndCollapse(intent);
#pragma warning restore CA1422
    }
}
