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
    const string Channel = "room", Toggle = "toggle", Door = "guests", Allow = "allow", Refuse = "refuse", Moving = "transfers", Arrived = "received";
    const int FileId = 2;
    readonly Dictionary<Guid, (TransferState State, int Percent)> notified = [];
    static readonly Handler main = new(Looper.MainLooper!);
    static ClipService? running;
    readonly HashSet<Guid> asked = [];
    string? shown;
    readonly ScreenOn screenOn = new();

    /// <summary>The main screen came or went.</summary>
    public static void ScreenChanged() => running?.RefreshGuests();
    public static bool IsRunning => running is not null;

    public static void Run(Context context) => context.StartForegroundService(new Intent(context, typeof(ClipService)));
    public static void Stop(Context context) => context.StopService(new Intent(context, typeof(ClipService)));

    public override IBinder? OnBind(Intent? intent) => null;

    public override void OnCreate()
    {
        base.OnCreate();
        var manager = (NotificationManager)GetSystemService(NotificationService)!;
        manager.CreateNotificationChannel(new NotificationChannel(Channel, "연결된 방", NotificationImportance.Low));
        manager.CreateNotificationChannel(new NotificationChannel(Door, "들어오려는 기기", NotificationImportance.High));
        manager.CreateNotificationChannel(new NotificationChannel(Moving, "파일 보내고 받는 중", NotificationImportance.Low));
        manager.CreateNotificationChannel(new NotificationChannel(Arrived, "받은 파일", NotificationImportance.Default));
        running = this;
        // Links may have dropped while the phone slept: look for the others when it wakes, not only when the app is opened.
        var wake = new IntentFilter(Intent.ActionScreenOn);
        wake.AddAction(Intent.ActionUserPresent);
        if (OperatingSystem.IsAndroidVersionAtLeast(33)) RegisterReceiver(screenOn, wake, ReceiverFlags.NotExported);
        else RegisterReceiver(screenOn, wake);
        Screenshots.Update(this);
        Hub.Session.Changed += Refresh;
        Hub.Session.Node.TransfersChanged += RefreshTransfersSoon;
    }

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        if (intent?.Action == Toggle) Hub.Session.SetPaused(!Hub.Session.Paused);
        if (intent?.Action is Allow or Refuse && Guid.TryParse(intent.Data?.SchemeSpecificPart, out var guest)) Hub.Session.Answer(guest, intent.Action == Allow);
        StartForeground(Id, Build(), ForegroundService.TypeConnectedDevice);
        if (!Hub.InRoom) { StopForeground(StopForegroundFlags.Remove); StopSelf(); }
        return StartCommandResult.Sticky;
    }

    public override void OnDestroy()
    {
        Hub.Session.Changed -= Refresh;
        Hub.Session.Node.TransfersChanged -= RefreshTransfersSoon;
        running = null;
        UnregisterReceiver(screenOn);
        Screenshots.Update(this);
        foreach (var id in asked) ((NotificationManager)GetSystemService(NotificationService)!).Cancel(id.ToString(), Id);
        base.OnDestroy();
    }

    sealed class ScreenOn : BroadcastReceiver
    {
        public override void OnReceive(Context? context, Intent? intent) => Hub.Session.Node.Hurry();
    }

    void RefreshTransfersSoon() => main.Post(RefreshTransfers);

    /// <summary>A progress bar while it runs, then one line on how it ended.</summary>
    void RefreshTransfers()
    {
        var manager = (NotificationManager)GetSystemService(NotificationService)!;
        foreach (var t in Hub.Session.Node.Transfers)
        {
            var now = (t.State, t.Percent);
            if (notified.TryGetValue(t.Id, out var before) ? before == now : t.State != TransferState.Running) continue;
            notified[t.Id] = now;
            var tag = t.Id.ToString();
            if (t.State == TransferState.Running)
            {
                manager.Notify(tag, FileId, new Notification.Builder(this, Moving)
                    .SetSmallIcon(t.Incoming ? Resource.Drawable.ic_down : Resource.Drawable.ic_up)!
                    .SetColor(GetColor(Resource.Color.primary))!
                    .SetContentTitle(t.Describe())!
                    .SetContentText(t.Incoming ? $"{t.PeerName}에게서 받는 중" : $"{t.PeerName}에게 보내는 중")!
                    .SetProgress(100, t.Percent, false)!
                    .SetOngoing(true)!
                    .SetOnlyAlertOnce(true)!
                    .SetGroup(Moving)!
                    .Build());
                continue;
            }
            manager.Cancel(tag, FileId);
            // A file sent is no news; one that arrived is, and so is one that did not get through.
            if (t is { State: TransferState.Done, Incoming: false }) continue;
            var done = t.State == TransferState.Done;
            var open = PendingIntent.GetActivity(this, t.Id.GetHashCode(), done ? Sharing.OpenIntent(t) : new Intent(this, typeof(MainActivity)).AddFlags(ActivityFlags.NewTask),
                PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent);
            manager.Notify(tag, FileId, new Notification.Builder(this, done ? Arrived : Moving)
                .SetSmallIcon(t.Incoming ? Resource.Drawable.ic_down : Resource.Drawable.ic_up)!
                .SetColor(GetColor(Resource.Color.primary))!
                .SetContentTitle(done ? $"받음: {t.Describe()}" : t.State == TransferState.Canceled ? $"멈춤: {t.Describe()}" : $"실패: {t.Describe()}")!
                .SetContentText(done ? $"{t.PeerName}에게서 · 다운로드 폴더" : t.Problem ?? "")!
                .SetContentIntent(open)!
                .SetAutoCancel(true)!
                .SetGroup(Arrived)!
                .Build());
        }
    }

    void RefreshGuests()
    {
        var manager = (NotificationManager)GetSystemService(NotificationService)!;
        IReadOnlyList<Guest> now = Hub.OnScreen ? [] : Hub.Session.Node.Guests;
        foreach (var gone in asked.Where(id => now.All(g => g.Id != id)).ToArray())
        {
            asked.Remove(gone);
            manager.Cancel(gone.ToString(), Id);
        }
        foreach (var guest in now)
            if (asked.Add(guest.Id)) manager.Notify(guest.Id.ToString(), Id, BuildGuest(guest));
    }

    Notification BuildGuest(Guest guest)
    {
        const PendingIntentFlags keep = PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent;
        var open = PendingIntent.GetActivity(this, 0, new Intent(this, typeof(MainActivity)).AddFlags(ActivityFlags.NewTask), keep);
        Notification.Action Button(string text, string action)
        {
            var answer = PendingIntent.GetService(this, 0, new Intent(this, typeof(ClipService)).SetAction(action).SetData(Android.Net.Uri.FromParts("guest", guest.Id.ToString(), null)), keep);
            var button = new Notification.Action.Builder(null, text, answer);
            // Whoever holds the locked phone must not be able to let someone in.
            if (OperatingSystem.IsAndroidVersionAtLeast(31)) button.SetAuthenticationRequired(true);
            return button.Build();
        }
        return new Notification.Builder(this, Door)
            .SetSmallIcon(Resource.Drawable.ic_copy)!
            .SetColor(GetColor(Resource.Color.primary))!
            .SetContentTitle($"{guest.Name}: 방에 들어오려고 합니다")!
            .SetContentText("모르는 기기면 거절하세요. 거절하면 초대도 닫힙니다.")!
            .SetContentIntent(open)!
            .AddAction(Button("거절", Refuse))!
            .AddAction(Button("허용", Allow))!
            .SetAutoCancel(true)!
            // Apart from the lasting one, or Android folds both together and hides the buttons.
            .SetGroup(Door)!
            .Build();
    }

    void Refresh()
    {
        main.Post(RefreshGuests);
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
