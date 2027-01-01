using System.Runtime.CompilerServices;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.OS;
using Android.Provider;
using Android.Text;
using Android.Views;
using Android.Views.InputMethods;
using ClipRoom.Core;
using static Android.Views.ViewGroup.LayoutParams;
using ClipboardManager = Android.Content.ClipboardManager;
using Uri = Android.Net.Uri;

namespace ClipRoom.Droid;

[MetaData("android.app.shortcuts", Resource = "@xml/shortcuts")]
[Activity(Name = "app.cliproom.MainActivity", Label = "ClipRoom", MainLauncher = true, Exported = true, LaunchMode = LaunchMode.SingleTask, WindowSoftInputMode = SoftInput.AdjustResize,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.SmallestScreenSize | ConfigChanges.ScreenLayout | ConfigChanges.Keyboard | ConfigChanges.KeyboardHidden | ConfigChanges.UiMode)]
public class MainActivity : Activity
{
    static readonly ConditionalWeakTable<ClipContent, Bitmap> thumbnails = [];
    readonly Handler main = new(Looper.MainLooper!);
    ClipSession session = null!;
    ClipboardManager clipboard = null!;
    Ui ui = null!;

    View back = null!, gear = null!;
    ImageView brand = null!;
    TextView topTitle = null!;
    LinearLayout lobby = null!, inside = null!, settings = null!;

    LinearLayout guestCards = null!;
    IReadOnlyList<Guest> shownGuests = [];
    Guid? removing;
    TextView evicted = null!, joinNote = null!;

    TextView lobbyTitle = null!, lobbyHint = null!, joinError = null!, createError = null!, addressNote = null!;
    LinearLayout rooms = null!, joinPanel = null!, addressPanel = null!;
    EditText codeBox = null!, roomName = null!, address = null!;
    Button join = null!, create = null!;

    TextView roomTitle = null!, statusText = null!, code = null!, noClips = null!;
    ImageView qr = null!;
    CheckBox keepOpen = null!;
    TextView inviteNote = null!, scanNote = null!;
    View inviteCard = null!;
    Button openInvite = null!, scan = null!;
    string? shownTicket;
    LinearLayout status = null!, devices = null!, clips = null!, todoSection = null!, todo = null!, files = null!;
    Button pause = null!;

    LinearLayout updateCard = null!;
    TextView updateTitle = null!, updateNote = null!, versionText = null!;
    Button installUpdate = null!, checkUpdate = null!;

    EditText deviceName = null!;
    TextView localAddress = null!;
    LinearLayout allSettings = null!, screenshotCard = null!, screenshotOffer = null!, sshKeys = null!;
    TextView sshKeyError = null!;
    IReadOnlyList<SavedSshKey> shownSshKeys = [];

    bool inSettings, joining, refreshing;
    Guid? selected;
    IReadOnlyList<NearbyRoom> shownRooms = [];
    ClipStamp? copiedRow;

    protected override void OnCreate(Bundle? state)
    {
        base.OnCreate(state);
        session = Hub.Session;
        clipboard = (ClipboardManager)GetSystemService(ClipboardService)!;
        ui = new Ui(this);
        SetContentView(Build());
        inSettings = state?.GetBoolean("settings") == true;
        session.Changed += RefreshSoon;
        session.Node.TransfersChanged += RefreshSoon;
        if (Hub.InRoom) ClipService.Run(this);
    }

    protected override void OnSaveInstanceState(Bundle state)
    {
        base.OnSaveInstanceState(state);
        state.PutBoolean("settings", inSettings);
    }

    protected override void OnDestroy()
    {
        session.Changed -= RefreshSoon;
        session.Node.TransfersChanged -= RefreshSoon;
        base.OnDestroy();
    }

    protected override void OnResume()
    {
        base.OnResume();
        clipboard.PrimaryClipChanged += OnCopied;
        Hub.OnScreen = true;
        ClipService.ScreenChanged();
        session.Node.Woke();
        Screenshots.Update(this);
        Refresh();
        Tick();
    }

    protected override void OnPause()
    {
        clipboard.PrimaryClipChanged -= OnCopied;
        Hub.OnScreen = false;
        ClipService.ScreenChanged();
        removing = null;
        main.RemoveCallbacksAndMessages(null);
        Volatile.Write(ref refreshing, false);
        base.OnPause();
    }

    void Tick() => main.PostDelayed(() => { Refresh(); Tick(); }, 30_000);

    void OnCopied(object? sender, EventArgs e) => Hub.SendClipboard(Hub.Why.Noticed);

    public override void OnWindowFocusChanged(bool hasFocus)
    {
        base.OnWindowFocusChanged(hasFocus);
        // Something may have been copied in another app before coming here.
        if (hasFocus) Hub.SendClipboard(Hub.Why.Noticed);
    }

    // ---- Layout ----

    View Build()
    {
        back = ui.IconButton(Resource.Drawable.ic_back, "뒤로", () => ShowSettings(false));
        brand = new ImageView(this) { LayoutParameters = new LinearLayout.LayoutParams(ui.Dp(32), ui.Dp(32)) };
        brand.SetImageResource(Resource.Drawable.ic_launcher_fg);
        brand.SetScaleType(ImageView.ScaleType.CenterCrop);
        (brand.ScaleX, brand.ScaleY) = (1.5f, 1.5f);
        topTitle = Ui.Grow(ui.Text("ClipRoom", 17, bold: true));
        gear = ui.IconButton(Resource.Drawable.ic_settings, "설정", () => ShowSettings(true));
        var top = ui.Line(8, back, brand, topTitle, gear);
        top.SetMinimumHeight(ui.Dp(56));
        top.SetPadding(ui.Dp(20), ui.Dp(4), ui.Dp(8), ui.Dp(4));

        BuildLobby();
        BuildInside();
        BuildSettings();
        updateTitle = ui.Text("");
        updateNote = ui.Small("");
        installUpdate = ui.Button("업데이트", Ui.Kind.Outline, Install);
        updateCard = ui.Card(ui.Line(12, Ui.Grow(ui.Stack(4, updateTitle, updateNote)), installUpdate));
        updateCard.SetPadding(ui.Dp(16), ui.Dp(12), ui.Dp(16), ui.Dp(12));
        guestCards = ui.Stack(8);
        var pages = ui.Stack(24, guestCards, updateCard);
        pages.SetPadding(ui.Dp(24), ui.Dp(16), ui.Dp(24), ui.Dp(32));
        foreach (var page in new[] { lobby, inside, settings }) pages.AddView(page, new LinearLayout.LayoutParams(MatchParent, WrapContent));
        var scroll = new ScrollView(this) { FillViewport = true, VerticalScrollBarEnabled = false };
        scroll.AddView(pages, new ViewGroup.LayoutParams(MatchParent, WrapContent));

        var root = new LinearLayout(this) { Orientation = Orientation.Vertical, FocusableInTouchMode = true, DefaultFocusHighlightEnabled = false };
        root.AddView(top, new LinearLayout.LayoutParams(MatchParent, WrapContent));
        root.AddView(scroll, new LinearLayout.LayoutParams(MatchParent, 0, 1));
        root.SetOnApplyWindowInsetsListener(new Insets());
        return root;
    }

    /// <summary>Android 15 draws apps under the system bars and the keyboard: keep clear of them.</summary>
    internal sealed class Insets : Java.Lang.Object, View.IOnApplyWindowInsetsListener
    {
        public WindowInsets OnApplyWindowInsets(View view, WindowInsets insets)
        {
            if (OperatingSystem.IsAndroidVersionAtLeast(30))
            {
                var edge = insets.GetInsets(WindowInsets.Type.SystemBars() | WindowInsets.Type.DisplayCutout() | WindowInsets.Type.Ime());
                view.SetPadding(edge.Left, edge.Top, edge.Right, edge.Bottom);
            }
            else
#pragma warning disable CA1422
                view.SetPadding(insets.SystemWindowInsetLeft, insets.SystemWindowInsetTop, insets.SystemWindowInsetRight, insets.SystemWindowInsetBottom);
#pragma warning restore CA1422
            return insets;
        }
    }

    void BuildLobby()
    {
        lobbyTitle = ui.H2("");
        lobbyHint = ui.Small("같은 와이파이의 다른 기기에서 방을 만들거나 “기기 초대”를 누르면 여기에 나타납니다.");
        rooms = ui.Card();

        codeBox = ui.Input("초대 코드", "초대 코드");
        codeBox.InputType = InputTypes.ClassText | InputTypes.TextFlagCapCharacters | InputTypes.TextFlagNoSuggestions | InputTypes.TextVariationVisiblePassword;
        codeBox.Typeface = Typeface.Monospace;
        codeBox.ImeOptions = ImeAction.Go;
        codeBox.TextChanged += (_, _) => 
        {
            Ui.Show(joinError, false);
            join.Enabled = !joining && CodeComplete;
            // The last character is as good as a tap.
            if (CodeComplete) Join();
        };
        codeBox.EditorAction += (_, _) => Join();
        join = ui.Button("들어가기", Ui.Kind.Primary, Join);
        join.Enabled = false;
        joinError = ui.Text("", 13, Resource.Color.danger);
        Ui.Show(joinError, false);
        joinNote = ui.Small(WaitNote);
        Ui.Show(joinNote, false);
        joinPanel = ui.Stack(8, ui.Line(8, Ui.Grow(codeBox), join), joinNote, joinError);
        joinPanel.SetPadding(ui.Dp(16), ui.Dp(4), ui.Dp(16), ui.Dp(16));

        roomName = ui.Input("방 이름", "방 이름");
        roomName.Text = "우리집";
        roomName.SetFilters([new InputFilterLengthFilter(Room.MaxNameLength)]);
        roomName.ImeOptions = ImeAction.Done;
        create = ui.Button("만들기", Ui.Kind.Outline, Create);
        createError = ui.Text("", 13, Resource.Color.danger);
        Ui.Show(createError, false);

        address = ui.Input("192.168.0.10", "기기 주소");
        address.InputType = InputTypes.ClassPhone;
        address.Text = session.Address?.Replace(":47810", "") ?? "";
        addressNote = ui.Small("");
        Ui.Show(addressNote, false);
        addressPanel = ui.Stack(8, ui.Small("공유기가 기기 찾기를 막고 있으면, 방에 있는 기기의 주소를 직접 입력하세요. 주소는 그 기기의 설정에 있습니다."),
            ui.Line(8, Ui.Grow(address), ui.Button("찾기", Ui.Kind.Outline, Find)), addressNote);
        Ui.Show(addressPanel, false);
        var help = ui.Text("방이 안 보이나요?", 15, Resource.Color.muted);
        help.SetPadding(0, ui.Dp(12), 0, ui.Dp(12));
        help.Click += (_, _) => Ui.Show(addressPanel, addressPanel.Visibility != ViewStates.Visible);

        scan = ui.Button("QR로 들어가기", Ui.Kind.Primary, Scan, Resource.Drawable.ic_qr);
        scanNote = ui.Text("", 13, Resource.Color.danger);
        evicted = ui.Text("", 13, Resource.Color.warning);
        Ui.Show(scanNote, false);
        lobby = ui.Stack(32, evicted, ui.Stack(16, lobbyTitle, lobbyHint, rooms, scan, scanNote),
            ui.Stack(8, ui.Label("새 방 만들기"), ui.Line(8, Ui.Grow(roomName), create), createError),
            ui.Stack(0, help, addressPanel));
    }

    const string WaitNote = "코드가 맞습니다. 방에 있는 기기에서 “허용”을 누르면 들어갑니다.";

    void BuildInside()
    {
        roomTitle = ui.H2("");
        statusText = ui.Text("", 13);
        status = ui.Line(8, statusText);
        status.SetPadding(ui.Dp(8), ui.Dp(4), ui.Dp(8), ui.Dp(4));
        var statusLine = new FrameLayout(this);
        statusLine.AddView(status, new FrameLayout.LayoutParams(WrapContent, WrapContent));

        var photo = ui.Button("사진 찍어 보내기", Ui.Kind.Primary, () => StartActivity(new Intent(this, typeof(CaptureActivity))), Resource.Drawable.ic_camera);

        code = ui.Text("", 20, bold: true);
        code.Typeface = Typeface.Create(Typeface.Monospace, TypefaceStyle.Bold);
        code.SetTextIsSelectable(true);
        qr = ui.Qr(140);
        var beside = ui.Line(16, qr, Ui.Grow(ui.Stack(4, ui.Label("초대 코드"), code, ui.Small("폰은 ClipRoom으로 QR을 찍고, PC는 목록에서 방을 골라 이 코드를 치세요."))));
        beside.SetGravity(GravityFlags.Top);
        keepOpen = ui.Check("계속 열어두기", ShowInvite);
        var close = ui.Text("초대 닫기", 15, Resource.Color.muted);
        close.SetPadding(ui.Dp(8), ui.Dp(12), ui.Dp(8), ui.Dp(12));
        close.Click += (_, _) => session.EndInvite();
        inviteNote = ui.Small("");
        inviteCard = ui.Card(ui.Stack(8, beside, ui.Line(8, Ui.Grow(keepOpen), close), inviteNote));
        inviteCard.SetPadding(ui.Dp(16), ui.Dp(16), ui.Dp(16), ui.Dp(16));
        openInvite = ui.Button("기기 초대", Ui.Kind.Outline, () => ShowInvite(false));

        devices = ui.Card();
        files = ui.Card();
        clips = ui.Card();
        noClips = ui.Small("아무 기기에서나 글이나 이미지를 복사하면 모든 기기에 바로 들어옵니다.");
        todo = ui.Card();
        todoSection = ui.Stack(8, ui.Label("다른 앱을 쓰는 동안에도 공유하려면"), todo);
        pause = ui.Button("", Ui.Kind.Outline, () => session.SetPaused(!session.Paused));
        var leave = ui.Button("방 나가기", Ui.Kind.Danger, () => { Hub.Leave(); Refresh(); });

        screenshotOffer = ui.Card();
        inside = ui.Stack(24, ui.Stack(8, roomTitle, statusLine), ui.Stack(8, photo, screenshotOffer), openInvite, inviteCard, todoSection,
            ui.Stack(8, ui.Label("최근 복사"), noClips, clips),
            ui.Stack(8, ui.Label("파일"), ui.Small("다른 앱에서 공유를 누르고 기기를 고르면 그 기기로 보냅니다. 받은 파일은 다운로드 폴더에 저장됩니다."), files),
            ui.Stack(8, ui.Label("기기"), devices),
            ui.Line(8, Ui.Grow(pause), Ui.Grow(leave)));
    }

    void BuildSettings()
    {
        deviceName = ui.Input("", "이 기기 이름");
        deviceName.SetFilters([new InputFilterLengthFilter(Room.MaxNameLength)]);
        localAddress = ui.Text("");
        localAddress.Typeface = Typeface.Monospace;
        localAddress.SetTextIsSelectable(true);
        allSettings = ui.Card();
        screenshotCard = ui.Card();
        sshKeys = ui.Card();
        sshKeyError = ui.Text("", 13, Resource.Color.danger);
        Ui.Show(sshKeyError, false);
        versionText = ui.Text(Updater.Current.ToString());
        checkUpdate = ui.Button("새 버전 확인", Ui.Kind.Outline, Check);
        settings = ui.Stack(24,
            ui.Stack(8, ui.Label("이 기기 이름"), ui.Line(8, Ui.Grow(deviceName), ui.Button("저장", Ui.Kind.Outline, () =>
            {
                session.Rename(deviceName.Text ?? "");
                deviceName.Text = session.Node.DeviceName;
                HideKeyboard();
                Hub.Say("저장했습니다");
            }))),
            ui.Stack(4, ui.Label("이 기기 주소"), localAddress, ui.Small("다른 기기에서 방이 안 보일 때 이 주소를 입력하세요.")),
            ui.Stack(8, ui.Label("백그라운드 공유"), allSettings),
            ui.Stack(8, ui.Label("스크린샷"), screenshotCard),
            ui.Stack(8, ui.Label("SSH 키"), sshKeys,
                ui.Line(8, Ui.Grow(ui.Button("기존 키 등록", Ui.Kind.Outline, ChooseSshKeys)),
                    Ui.Grow(ui.Button("새 키 만들기", Ui.Kind.Outline, () => StartActivity(new Intent(this, typeof(SshKeyActivity)))))),
                sshKeyError,
                ui.Small("등록한 키의 공개키를 바로 복사합니다. 공개키(.pub)나 비밀키 파일을 고르면 공개키만 앱에 저장합니다.")),
            ui.Stack(8, ui.Label("연결 기록"), ui.Small("기기가 끊기거나 서로 못 찾은 이유가 남습니다. 기기 이름과 집 안 주소만 있고, 복사한 내용이나 초대 코드는 없습니다."),
                ui.Button("연결 기록 복사", Ui.Kind.Outline, () => { Hub.Put(ClipContent.FromText(session.Node.Log.ToString())); Hub.Say("복사했습니다"); })),
            ui.Stack(8, ui.Label("버전"), ui.Line(8, Ui.Grow(versionText), checkUpdate)),
            ui.Small("복사한 것을 보내는 다른 방법: 글을 선택하고 나오는 메뉴나 공유 메뉴에서 “ClipRoom으로 보내기”, 알림의 “복사한 것 보내기”, 빠른 설정의 “클립보드 보내기” 타일."));
    }

    // ---- Actions ----

    void ShowSettings(bool on)
    {
        inSettings = on;
        HideKeyboard();
        if (on)
        {
            deviceName.Text = session.Node.DeviceName;
            localAddress.Text = ClipNode.LocalAddress ?? "네트워크에 연결되지 않음";
            Ui.Show(sshKeyError, false);
        }
        Refresh();
    }

    void ChooseSshKeys()
    {
        var pick = new Intent(Intent.ActionOpenDocument).AddCategory(Intent.CategoryOpenable).SetType("*/*").PutExtra(Intent.ExtraAllowMultiple, true);
        try { StartActivityForResult(pick, PickSshKeys); }
        catch (ActivityNotFoundException) { sshKeyError.Text = "파일을 고를 화면을 열 수 없습니다."; Ui.Show(sshKeyError, true); }
    }

    protected override void OnActivityResult(int request, Result outcome, Intent? data)
    {
        base.OnActivityResult(request, outcome, data);
        if (request != PickSshKeys || outcome != Result.Ok || data is null) return;
        var picked = new List<Android.Net.Uri>();
        if (data.ClipData is { } many) for (var i = 0; i < many.ItemCount; i++) { if (many.GetItemAt(i)?.Uri is { } uri) picked.Add(uri); }
        else if (data.Data is { } one) picked.Add(one);
        var resolver = ApplicationContext!.ContentResolver!;
        // A file may come from a slow place, such as a drive in the cloud.
        Task.Run(() =>
        {
            var read = picked.Select(uri => (Name: SshKeyActivity.NameOf(resolver, uri), Key: ReadSshKey(resolver, uri))).ToList();
            RunOnUiThread(() =>
            {
                var problems = new List<string>();
                var added = 0;
                foreach (var (file, key) in read)
                {
                    var name = file.EndsWith(".pub", StringComparison.OrdinalIgnoreCase) ? file[..^4] : file;
                    if (key is null) problems.Add($"{file}: SSH 키가 아니거나 읽을 수 없는 형식입니다. .pub 파일을 골라 주세요.");
                    else if (session.AddSshPublicKey(name, key)) added++;
                    else problems.Add($"{file}: 이미 등록된 키입니다.");
                }
                if (IsDestroyed) return;
                if (!inSettings) ShowSettings(true);
                sshKeyError.Text = string.Join("\n", problems);
                Ui.Show(sshKeyError, problems.Count > 0);
                if (added > 0) Hub.Say("등록했습니다");
                Refresh();
            });
        });
    }

    /// <summary>Only the public key leaves this method, also when the file is a private key.</summary>
    static SshPublicKey? ReadSshKey(ContentResolver resolver, Android.Net.Uri uri)
    {
        var bytes = new byte[SshPublicKey.MaxFile + 1];
        try
        {
            using var stream = resolver.OpenInputStream(uri);
            if (stream is null) return null;
            var length = stream.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
            if (length == bytes.Length) return null;
            var text = System.Text.Encoding.UTF8.GetString(bytes, 0, length);
            return SshPublicKey.Parse(text) ?? SshPublicKey.FromPrivateFile(text);
        }
        catch (Exception) { return null; /* gone, or the app that holds it refuses */ }
        finally { Array.Clear(bytes); }
    }

    void RefreshSshKeys()
    {
        var now = session.SshPublicKeys;
        Ui.Show(sshKeys, now.Count > 0);
        // The buttons must not be swapped under the finger.
        if (now.SequenceEqual(shownSshKeys)) return;
        shownSshKeys = now;
        sshKeys.RemoveAllViews();
        foreach (var saved in now)
        {
            if (sshKeys.ChildCount > 0) sshKeys.AddView(ui.Rule());
            var key = SshPublicKey.Parse(saved.Line);
            var remove = ui.Text("빼기", 15, Resource.Color.muted);
            remove.SetPadding(ui.Dp(8), ui.Dp(12), ui.Dp(8), ui.Dp(12));
            remove.ContentDescription = $"{saved.Name} 목록에서 빼기";
            remove.Click += (_, _) => session.RemoveSshPublicKey(saved);
            var copy = ui.Button("복사", Ui.Kind.Outline, () => { Hub.Put(ClipContent.FromText(saved.Line)); Hub.Say("공개키를 복사했습니다"); });
            copy.ContentDescription = $"{saved.Name} 공개키 복사";
            var note = key is null ? "" : key.Comment.Length == 0 ? key.Type : $"{key.Type} · {key.Comment}";
            sshKeys.AddView(ui.Row(ui.Icon(Resource.Drawable.ic_key), saved.Name, note, ui.Line(4, remove, copy)));
        }
    }

#pragma warning disable CS0672, CA1422 // the old back call still works everywhere
    public override void OnBackPressed()
    {
        if (inSettings) ShowSettings(false); else base.OnBackPressed();
    }
#pragma warning restore CS0672, CA1422

    async void Create()
    {
        create.Enabled = false;
        Ui.Show(createError, false);
        try
        {
            await session.CreateAsync(roomName.Text ?? "");
            EnteredRoom();
        }
        catch (Exception e)
        {
            createError.Text = "방을 만들지 못했습니다: " + e.Message;
            Ui.Show(createError, true);
        }
        create.Enabled = true;
    }

    async void ShowInvite(bool standing)
    {
        openInvite.Enabled = keepOpen.Enabled = false;
        try { await session.InviteAsync(standing); }
        catch (Exception e) { Hub.Say("초대를 열지 못했습니다: " + e.Message); }
        openInvite.Enabled = keepOpen.Enabled = true;
    }

    void Scan()
    {
        Ui.Show(scanNote, false);
        Scanner.Scan(this, async ticket =>
        {
            scan.Enabled = false;
            scanning = true;
            var label = scan.TextFormatted;
            scan.Text = "들어가는 중…";
            var problem = "";
            try
            {
                var result = await session.JoinAsync(ticket);
                if (result == JoinResult.Joined) EnteredRoom();
                else problem = result switch
                {
                    JoinResult.WrongCode => "이미 닫힌 초대입니다. 상대 기기에서 “기기 초대”를 다시 눌러 주세요.",
                    JoinResult.Refused => RefusedNote,
                    JoinResult.NoAnswer => NoAnswerNote,
                    _ => "상대 기기와 연결하지 못했습니다. 두 기기가 같은 와이파이에 있는지 확인해 주세요.",
                };
            }
            catch (Exception e) { problem = "오류가 나서 들어가지 못했습니다: " + e.Message; }
            scan.Enabled = true;
            scanning = false;
            scan.TextFormatted = label;
            scanNote.SetTextColor(ui.C(Resource.Color.danger));
            scanNote.Text = problem;
            Ui.Show(scanNote, problem.Length > 0);
        });
    }

    const string RefusedNote = "방에 있는 기기에서 거절했습니다.", NoAnswerNote = "방에 있는 기기에서 아무도 “허용”을 누르지 않았습니다. 다시 시도해 주세요.";
    bool scanning;

    NearbyRoom? Selected => shownRooms.FirstOrDefault(r => r.Invite == selected);
    bool CodeComplete => Selected is { } room && InviteCode.IsComplete(codeBox.Text ?? "", room);

    async void Join()
    {
        var typed = codeBox.Text ?? "";
        if (joining || !CodeComplete || Selected is not { } target) return;
        joining = true;
        join.Enabled = false;
        join.Text = "확인 중…";
        Ui.Show(joinError, false);
        JoinResult? result = null;
        var problem = "";
        try { result = await session.JoinAsync(target, typed); }
        catch (Exception e) { problem = "오류가 나서 들어가지 못했습니다: " + e.Message; }
        joining = false;
        join.Text = "들어가기";
        Ui.Show(joinNote, false);
        if (result == JoinResult.Joined)
        {
            selected = null;
            codeBox.Text = "";
            EnteredRoom();
            return;
        }
        joinError.Text = result switch
        {
            JoinResult.WrongCode => "코드가 맞지 않습니다. 방에 있는 기기의 화면에서 다시 확인해 주세요.",
            JoinResult.Unreachable => "방의 기기와 연결하지 못했습니다. 그 기기가 켜져 있는지, 방화벽이 ClipRoom을 막지 않는지 확인해 주세요.",
            JoinResult.Refused => RefusedNote,
            JoinResult.NoAnswer => NoAnswerNote,
            _ => problem,
        };
        Ui.Show(joinError, true);
        join.Enabled = true;
        Refresh();
    }

    void EnteredRoom()
    {
        HideKeyboard();
        Hub.Entered();
        // The notification holds the send buttons.
        if (OperatingSystem.IsAndroidVersionAtLeast(33) && !NotificationsOn) RequestPermissions([Android.Manifest.Permission.PostNotifications], 1);
        Refresh();
    }

#if PLAY
    void Check() => Open(new Intent(Intent.ActionView, Uri.Parse("market://details?id=" + PackageName)));
#else
    async void Check()
    {
        checkUpdate.Enabled = false;
        versionText.Text = $"{Updater.Current} · 확인 중…";
        string result;
        try { result = await session.CheckForUpdate(Hub.Updater) is { } found ? $"새 버전 {found.Version}이 있습니다" : "최신 버전입니다"; }
        catch (InvalidDataException e) { result = e.Message; }
        catch (Exception) { result = "확인하지 못했습니다"; }
        versionText.Text = $"{Updater.Current} · {result}";
        checkUpdate.Enabled = true;
    }
#endif

    /// <summary>The browser downloads it. Android then only accepts it with the same signature as this app.</summary>
    void Install()
    {
        if (session.Newer is { } update) Open(new Intent(Intent.ActionView, Uri.Parse(Updater.Page(update))));
    }

    void Find()
    {
        var ok = session.SetAddress(address.Text ?? "");
        addressNote.Text = ok ? "찾는 중입니다. 찾으면 위 목록에 나타납니다." : "192.168.0.10 같은 형식으로 입력해 주세요.";
        addressNote.SetTextColor(ui.C(ok ? Resource.Color.muted : Resource.Color.danger));
        Ui.Show(addressNote, true);
        if (ok) HideKeyboard();
    }

    void HideKeyboard()
    {
        ((InputMethodManager)GetSystemService(InputMethodService)!).HideSoftInputFromWindow(Window!.DecorView.WindowToken, HideSoftInputFlags.None);
        CurrentFocus?.ClearFocus();
    }

    void CopyAgain(Clip clip)
    {
        Hub.Put(clip.Content);
        session.Copied(clip.Content);
        copiedRow = session.Node.Latest?.Stamp;
        Refresh();
        main.PostDelayed(() => { copiedRow = null; Refresh(); }, 1500);
    }

    // ---- Permissions that keep sharing alive ----

    bool NotificationsOn => ((NotificationManager)GetSystemService(NotificationService)!).AreNotificationsEnabled();
    bool BatteryFree => ((PowerManager)GetSystemService(PowerService)!).IsIgnoringBatteryOptimizations(PackageName);

    void FillTodo(LinearLayout card, bool onlyMissing)
    {
        card.RemoveAllViews();
        void Item(int icon, string title, string note, bool done, Action open)
        {
            if (done && onlyMissing) return;
            if (card.ChildCount > 0) card.AddView(ui.Rule());
            var end = done ? (View)ui.Icon(Resource.Drawable.ic_check, 20, Resource.Color.positive) : ui.Text("켜기", 15, Resource.Color.primary, bold: true);
            card.AddView(ui.Row(ui.Icon(icon), title, note, end, open));
        }
#if AUTO_SHARE
        Item(Resource.Drawable.ic_copy, "자동 공유", "다른 앱에서 복사하면 바로 보냅니다. 접근성 설정의 “설치된 앱”에서 ClipRoom 자동 공유를 켜세요." + (OperatingSystem.IsAndroidVersionAtLeast(33) ? "" : " Android 12 이하에서는 놓치는 앱이 있습니다."),
            AutoShareService.IsOn(this), () => Open(new Intent(Settings.ActionAccessibilitySettings)));
#endif
        Item(Resource.Drawable.ic_phone, "배터리 제한 해제", "화면이 꺼져 있어도 연결을 유지합니다. 앱 정보의 “배터리”에서 “제한 없음”을 고르세요.", BatteryFree,
            () => Open(new Intent(Settings.ActionApplicationDetailsSettings, Uri.Parse("package:" + PackageName))));
        Item(Resource.Drawable.ic_text, "알림", "알림에서 복사한 것이나 사진을 바로 보냅니다.", NotificationsOn,
            () => Open(new Intent(Settings.ActionAppNotificationSettings).PutExtra(Settings.ExtraAppPackage, PackageName)!));
    }

    const int AskPhotos = 2, PickSshKeys = 3;

    void FillScreenshots(LinearLayout card)
    {
        card.RemoveAllViews();
        var (wanted, allowed) = (Screenshots.Wanted, Screenshots.Allowed(this));
        const string what = "화면을 캡처하면 바로 이 폰과 다른 기기의 클립보드에 넣습니다.";
        var note = !wanted ? what
            : allowed ? "켜짐 · " + what
            : "사진 접근 권한이 필요합니다. “모두 허용”을 고르세요.";
        var end = ui.Text(wanted && allowed ? "끄기" : wanted ? "허용" : "켜기", 15, wanted && allowed ? Resource.Color.muted : Resource.Color.primary, bold: true);
        card.AddView(ui.Row(ui.Icon(Resource.Drawable.ic_image), "스크린샷 자동 보내기", note, end, () =>
        {
            // Off, or on without the permission: the tap turns it on and asks. On: off.
            var on = !(wanted && allowed);
            session.SetSendScreenshots(on);
            if (on && !allowed) RequestPermissions([Screenshots.Needed], AskPhotos);
            Screenshots.Update(this);
            Refresh();
        }));
    }

    public override void OnRequestPermissionsResult(int requestCode, string[] permissions, Permission[] grantResults)
    {
        base.OnRequestPermissionsResult(requestCode, permissions, grantResults);
        if (requestCode != AskPhotos) return;
        // Refused for good: only the app's settings can turn it on now.
        if (!Screenshots.Allowed(this) && !ShouldShowRequestPermissionRationale(Screenshots.Needed))
        {
            Hub.Say("권한에서 “사진 및 동영상”을 “모두 허용”으로 바꿔 주세요");
            Open(new Intent(Settings.ActionApplicationDetailsSettings, Uri.Parse("package:" + PackageName)));
        }
        Screenshots.Update(this);
        Refresh();
    }

    void Open(Intent screen)
    {
        try { StartActivity(screen); } catch (ActivityNotFoundException) { Hub.Say("이 기기에는 그 설정 화면이 없습니다"); }
    }

    // ---- Drawing ----

    void RefreshSoon()
    {
        if (Interlocked.Exchange(ref refreshing, true)) return;
        main.Post(() => { Volatile.Write(ref refreshing, false); Refresh(); });
    }

    void Refresh()
    {
        if (inSettings) RefreshSshKeys();
        var room = session.Node.Room;
        Ui.Show(back, inSettings);
        Ui.Show(settings, inSettings);
        Ui.Show(brand, !inSettings);
        Ui.Show(gear, !inSettings);
        topTitle.Text = inSettings ? "설정" : "ClipRoom";
        Ui.Show(lobby, !inSettings && room is null);
        Ui.Show(inside, !inSettings && room is not null);
        Ui.Show(updateCard, session.Newer is not null);
        if (session.Newer is { } update && updateTitle.Text?.Contains(update.Version.ToString()) != true)
        {
            updateTitle.Text = $"새 버전 {update.Version}이 나왔습니다";
            updateNote.Text = "브라우저에서 받은 파일을 눌러 설치하세요. 방과 설정은 그대로 남습니다.";
        }
        RefreshGuests();
        if (inSettings)
        {
            FillTodo(allSettings, onlyMissing: false);
            FillScreenshots(screenshotCard);
        }
        else if (room is null) RefreshLobby();
        else RefreshRoom(room);
    }

    void RefreshGuests()
    {
        var now = session.Node.Guests;
        Ui.Show(guestCards, now.Count > 0);
        // The buttons must not be swapped under the finger.
        if (now.SequenceEqual(shownGuests)) return;
        shownGuests = now;
        guestCards.RemoveAllViews();
        foreach (var g in now)
        {
            var head = ui.Line(12, ui.Icon(g.Platform == "android" ? Resource.Drawable.ic_phone : Resource.Drawable.ic_window, color: Resource.Color.highlight),
                Ui.Grow(ui.Stack(4, ui.Text(g.Name, lines: 1), ui.Small("방에 들어오려고 합니다"))));
            var card = ui.Card(ui.Stack(12, head, ui.Small("모르는 기기면 거절하세요. 거절하면 초대도 닫힙니다."),
                ui.Line(8, Ui.Grow(ui.Button("거절", Ui.Kind.Outline, () => session.Answer(g.Id, false))), Ui.Grow(ui.Button("허용", Ui.Kind.Primary, () => session.Answer(g.Id, true))))));
            card.SetPadding(ui.Dp(16), ui.Dp(16), ui.Dp(16), ui.Dp(16));
            guestCards.AddView(card, new LinearLayout.LayoutParams(MatchParent, WrapContent));
        }
    }

    void RefreshLobby()
    {
        Ui.Show(evicted, session.EvictedFrom is not null);
        evicted.Text = $"“{session.EvictedFrom}” 방에서 내보내졌습니다. 다시 들어가려면 새 초대가 필요합니다.";
        var asking = session.Node.WaitingForAnswer;
        Ui.Show(joinNote, joining && asking);
        if (scanning && asking)
        {
            scanNote.SetTextColor(ui.C(Resource.Color.muted));
            scanNote.Text = WaitNote;
            Ui.Show(scanNote, true);
        }
        // While a code is checked the list must not move under the user.
        if (joining) return;
        var now = session.Node.NearbyRooms;
        if (now.All(r => r.Invite != selected)) selected = null;
        lobbyTitle.Text = now.Count == 0 ? "주변에서 방을 찾고 있습니다" : $"주변에 방이 {now.Count}개 있습니다";
        var other = session.Node.OtherVersionNearby;
        lobbyHint.Text = other ? "다른 버전의 ClipRoom을 쓰는 기기가 주변에 있습니다. 버전이 다르면 서로 보이지 않으니, 모든 기기를 업데이트해 주세요." : "같은 와이파이의 다른 기기에서 방을 만들거나 “기기 초대”를 누르면 여기에 나타납니다.";
        lobbyHint.SetTextColor(ui.C(other ? Resource.Color.warning : Resource.Color.muted));
        Ui.Show(lobbyHint, now.Count == 0 || other);
        Ui.Show(rooms, now.Count > 0);
        // Rebuilding would close the keyboard, so only when the list differs.
        if (now.SequenceEqual(shownRooms)) return;
        shownRooms = now;
        FillRooms();
    }

    void FillRooms()
    {
        var typing = codeBox.HasFocus;
        rooms.RemoveAllViews();
        foreach (var r in shownRooms)
        {
            if (rooms.ChildCount > 0) rooms.AddView(ui.Rule());
            rooms.AddView(ui.Row(ui.Icon(Resource.Drawable.ic_window), r.Name, $"{r.Host}에서 초대 중", click: () =>
            {
                if (selected == r.Invite) return;
                selected = r.Invite;
                codeBox.Text = "";
                codeBox.Hint = $"초대 코드 {r.CodeLength}자리";
                FillRooms();
                FocusCode();
            }));
            if (r.Invite == selected) rooms.AddView(joinPanel);
        }
        if (typing && selected is not null) FocusCode();
    }

    void FocusCode() => codeBox.Post(() =>
    {
        codeBox.RequestFocus();
        ((InputMethodManager)GetSystemService(InputMethodService)!).ShowSoftInput(codeBox, ShowFlags.Implicit);
    });

    void RefreshRoom(Room room)
    {
        var members = session.Node.Members;
        var paused = session.Paused;
        roomTitle.Text = room.Name;
        var good = !paused && members.Count > 0;
        statusText.Text = "●  " + (paused ? "공유 일시정지"
            : members.Count == 0 && session.Node.OtherVersionNearby ? "다른 버전 감지 · 모든 기기를 업데이트하세요"
            : members.Count == 0 ? "다른 기기를 기다리는 중" : $"기기 {members.Count + 1}대가 클립보드를 공유하는 중");
        statusText.SetTextColor(ui.C(good ? Resource.Color.positive : Resource.Color.warning));
        status.Background = ui.Box(good ? Resource.Color.positive_tint : Resource.Color.warning_tint, 4);
        RefreshInvite();
        // Yellow marks the one thing to look at: the code, as long as nobody else is here.
        code.SetTextColor(ui.C(members.Count == 0 ? Resource.Color.highlight : Resource.Color.text));
        pause.Text = paused ? "다시 공유" : "일시정지";

        // Offered here until it works; to turn it off is in the settings.
        var offer = !(Screenshots.Wanted && Screenshots.Allowed(this));
        Ui.Show(screenshotOffer, offer);
        if (offer) FillScreenshots(screenshotOffer);
        FillTodo(todo, onlyMissing: true);
        Ui.Show(todoSection, todo.ChildCount > 0);

        devices.RemoveAllViews();
        devices.AddView(ui.Row(ui.Icon(Resource.Drawable.ic_phone), session.Node.DeviceName, null, ui.Small("이 기기")));
        foreach (var d in session.Node.Devices)
        {
            var sure = removing == d.Id;
            var remove = ui.Text(sure ? "정말 내보내기" : "내보내기", 15, sure ? Resource.Color.danger : Resource.Color.muted);
            remove.SetPadding(ui.Dp(8), ui.Dp(12), 0, ui.Dp(12));
            remove.Click += (_, _) => RemoveDevice(d.Id);
            devices.AddView(ui.Rule());
            devices.AddView(ui.Row(ui.Icon(d.Platform == "android" ? Resource.Drawable.ic_phone : Resource.Drawable.ic_window), d.Name,
                sure ? "다시 초대해야 들어올 수 있습니다" : !d.Connected ? "연결 안 됨" : d.Relayed ? "연결됨 · 다른 기기를 거쳐서" : d.TakesFiles ? "연결됨" : "연결됨 · 업데이트해야 파일을 받을 수 있습니다", remove));
        }
        RefreshFiles();

        var history = session.Node.History;
        Ui.Show(noClips, history.Count == 0);
        Ui.Show(clips, history.Count > 0);
        clips.RemoveAllViews();
        foreach (var clip in history)
        {
            if (clips.ChildCount > 0) clips.AddView(ui.Rule());
            var done = copiedRow == clip.Stamp;
            var end = ui.Icon(done ? Resource.Drawable.ic_check : Resource.Drawable.ic_copy, 16, done ? Resource.Color.positive : Resource.Color.faint);
            clips.AddView(ui.Row(Picture(clip.Content), clip.Content.Preview(), $"{clip.OriginName} · {Ago(clip.At)}", end, () => CopyAgain(clip)));
        }
    }

    void RefreshFiles()
    {
        var transfers = session.Node.Transfers;
        Ui.Show(files, transfers.Count > 0);
        files.RemoveAllViews();
        foreach (var t in transfers)
        {
            if (files.ChildCount > 0) files.AddView(ui.Rule());
            var size = ClipContent.FormatSize(t.Size);
            var (note, color) = t.State switch
            {
                TransferState.Running => ($"{(t.Incoming ? $"{t.PeerName}에게서 받는 중" : $"{t.PeerName}에게 보내는 중")} · {ClipContent.FormatSize(t.Done)} / {size}", Resource.Color.muted),
                TransferState.Done => ($"{(t.Incoming ? $"{t.PeerName}에게서 받음" : $"{t.PeerName}에게 보냄")} · {size} · {Ago(t.Started)}", Resource.Color.muted),
                TransferState.Canceled => ($"멈춤 · {t.Problem ?? "멈췄습니다"}", Resource.Color.faint),
                _ => ($"실패 · {t.Problem}", Resource.Color.danger),
            };
            View? end = null;
            Action? tap = null;
            if (t.State == TransferState.Running)
            {
                var stop = ui.Text("멈추기", 15, Resource.Color.muted);
                stop.SetPadding(ui.Dp(8), ui.Dp(12), 0, ui.Dp(12));
                stop.Click += (_, _) => t.Cancel();
                end = stop;
            }
            else if (t.Incoming && t.Saved.Count > 0)
            {
                end = ui.Text("열기", 15, Resource.Color.primary, bold: true);
                tap = () => Open(Sharing.OpenIntent(t));
            }
            var row = ui.Row(ui.Icon(t.Incoming ? Resource.Drawable.ic_down : Resource.Drawable.ic_up, color: t.State == TransferState.Running ? Resource.Color.primary : 0), t.Describe(), note, end, tap);
            if (color != Resource.Color.muted) Recolor(row, note, ui.C(color));
            if (t.State == TransferState.Running)
            {
                var bar = new ProgressBar(this, null, Android.Resource.Attribute.ProgressBarStyleHorizontal) { Max = 100, Progress = t.Percent, Indeterminate = false };
                bar.ProgressTintList = Android.Content.Res.ColorStateList.ValueOf(ui.C(Resource.Color.primary));
                bar.ProgressBackgroundTintList = Android.Content.Res.ColorStateList.ValueOf(ui.C(Resource.Color.line));
                var holder = ui.Stack(0, row, bar);
                bar.LayoutParameters = new LinearLayout.LayoutParams(MatchParent, ui.Dp(4)) { LeftMargin = ui.Dp(16), RightMargin = ui.Dp(16), BottomMargin = ui.Dp(12) };
                files.AddView(holder);
            }
            else files.AddView(row);
        }
    }

    /// <summary>The note of a row in another colour: found by its text.</summary>
    static void Recolor(View view, string text, Color color)
    {
        if (view is TextView words && words.Text == text) { words.SetTextColor(color); return; }
        if (view is ViewGroup group)
            for (var i = 0; i < group.ChildCount; i++) Recolor(group.GetChildAt(i)!, text, color);
    }

    /// <summary>The first tap asks, the second one does it.</summary>
    void RemoveDevice(Guid id)
    {
        if (removing == id)
        {
            removing = null;
            session.Remove(id);
        }
        else
        {
            removing = id;
            main.PostDelayed(() => { if (removing == id) { removing = null; Refresh(); } }, 5000);
        }
        Refresh();
    }

    void RefreshInvite()
    {
        var invite = session.Node.Invite;
        var ticket = session.Node.Ticket;
        Ui.Show(openInvite, invite is null);
        Ui.Show(inviteCard, invite is not null);
        if (invite is null || ticket is null) { shownTicket = null; return; }
        if (shownTicket != ticket.ToString())
        {
            shownTicket = ticket.ToString();
            ui.Fill(qr, ticket.Qr());
        }
        code.Text = InviteCode.Format(invite.Code);
        keepOpen.Checked = invite.Standing;
        inviteNote.Text = invite.Until is { } until
            ? $"{Math.Max(1, (int)Math.Ceiling((until - DateTimeOffset.Now).TotalMinutes))}분 뒤 저절로 닫힙니다. 들어온 기기는 그대로 남습니다."
            : "닫을 때까지 같은 코드를 쓸 수 있고, 새 기기는 여기서 허용해야 들어옵니다. 열려 있는 동안 같은 와이파이의 누구나 방 이름과 이 기기 이름을 볼 수 있습니다.";
    }

    View Picture(ClipContent content)
    {
        if (content.Kind == ClipKind.Text) return ui.Icon(Resource.Drawable.ic_text);
        if (!thumbnails.TryGetValue(content, out var small))
        {
            // Decoded once in the background; the row shows an icon until then.
            Task.Run(() =>
            {
                if (Pictures.Thumbnail(content.Data, ui.Dp(40)) is not { } made) return;
                thumbnails.AddOrUpdate(content, made);
                RefreshSoon();
            });
            return ui.Icon(Resource.Drawable.ic_image);
        }
        var view = new ImageView(this) { LayoutParameters = new LinearLayout.LayoutParams(ui.Dp(40), ui.Dp(40)), ClipToOutline = true, Background = ui.Box(Resource.Color.surface2, 4) };
        view.SetScaleType(ImageView.ScaleType.CenterCrop);
        view.SetImageBitmap(small);
        return view;
    }

    static string Ago(DateTimeOffset at)
    {
        var passed = DateTimeOffset.Now - at;
        return passed.TotalMinutes < 1 ? "방금" : passed.TotalHours < 1 ? $"{(int)passed.TotalMinutes}분 전"
            : passed.TotalDays < 1 ? $"{(int)passed.TotalHours}시간 전" : at.LocalDateTime.ToString("M월 d일");
    }
}
