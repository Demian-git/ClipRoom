using Android.Content;
using Android.Content.PM;
using Android.OS;
using ClipRoom.Core;

namespace ClipRoom.Droid;

/// <summary>Keeps the connections alive while the app is not on screen, and holds the send buttons in its notification.</summary>
[Service(Name = "app.cliproom.ClipService", ForegroundServiceType = ForegroundService.TypeConnectedDevice, Exported = false)]
public class ClipService : Service
{
    const int Id = 1;
    const string Channel = "room", Toggle = "toggle";
    string? shown;

    public static void Run(Context context) => context.StartForegroundService(new Intent(context, typeof(ClipService)));
    public static void Stop(Context context) => context.StopService(new Intent(context, typeof(ClipService)));

    public override IBinder? OnBind(Intent? intent) => null;

    public override void OnCreate()
    {
        base.OnCreate();
        var manager = (NotificationManager)GetSystemService(NotificationService)!;
        manager.CreateNotificationChannel(new NotificationChannel(Channel, "연결된 방", NotificationImportance.Low));
        Hub.Session.Changed += Refresh;
    }

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        if (intent?.Action == Toggle) Hub.Session.SetPaused(!Hub.Session.Paused);
        StartForeground(Id, Build(), ForegroundService.TypeConnectedDevice);
        if (!Hub.InRoom) { StopForeground(StopForegroundFlags.Remove); StopSelf(); }
        return StartCommandResult.Sticky;
    }

    public override void OnDestroy()
    {
        Hub.Session.Changed -= Refresh;
        base.OnDestroy();
    }

    void Refresh()
    {
        if (!Hub.InRoom) return;
        if (Words() == shown) return;
        ((NotificationManager)GetSystemService(NotificationService)!).Notify(Id, Build());
    }

    static string Words()
    {
        var members = Hub.Session.Node.Members.Count;
        return Hub.Session.Paused ? "공유 일시정지" : members == 0 ? "다른 기기를 기다리는 중" : $"기기 {members + 1}대가 클립보드를 공유하는 중";
    }

    Notification Build()
    {
        shown = Words();
        const PendingIntentFlags keep = PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent;
        PendingIntent Open(Type screen) => PendingIntent.GetActivity(this, 0, new Intent(this, screen).AddFlags(ActivityFlags.NewTask), keep)!;
        var toggle = PendingIntent.GetService(this, 0, new Intent(this, typeof(ClipService)).SetAction(Toggle), keep);
        Notification.Action Button(string text, PendingIntent? intent) => new Notification.Action.Builder(null, text, intent).Build();
        return new Notification.Builder(this, Channel)
            .SetSmallIcon(Resource.Drawable.ic_copy)!
            .SetColor(GetColor(Resource.Color.primary))!
            .SetContentTitle(Hub.Session.Node.Room?.Name ?? "ClipRoom")!
            .SetContentText(shown)!
            .SetContentIntent(Open(typeof(MainActivity)))!
            .AddAction(Button("복사한 것 보내기", Open(typeof(SendActivity))))!
            .AddAction(Button("사진 찍어 보내기", Open(typeof(CaptureActivity))))!
            .AddAction(Button(Hub.Session.Paused ? "다시 공유" : "일시정지", toggle))!
            .SetOngoing(true)!
            .SetForegroundServiceBehavior()
            .Build();
    }
}

static class NotificationExtras
{
    public static Notification.Builder SetForegroundServiceBehavior(this Notification.Builder builder) =>
        OperatingSystem.IsAndroidVersionAtLeast(31) ? builder.SetForegroundServiceBehavior((int)NotificationForegroundService.Immediate)! : builder;
}

/// <summary>Back in the room after a restart of the phone or an update of the app.</summary>
[BroadcastReceiver(Name = "app.cliproom.BootReceiver", Exported = false)]
[IntentFilter([Intent.ActionBootCompleted, Intent.ActionMyPackageReplaced])]
public class BootReceiver : BroadcastReceiver
{
    public override void OnReceive(Context? context, Intent? intent)
    {
        if (context is not null && Hub.InRoom) ClipService.Run(context);
    }
}
