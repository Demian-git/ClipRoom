using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using ClipRoom.Core;

namespace ClipRoom.Desktop;

public partial class MainWindow : Window
{
    readonly ClipSession session;
    readonly Action<ClipContent> putOnClipboard;
    readonly DispatcherTimer clock;
    bool inSettings;

    // The code field stays the same while the list around it is rebuilt.
    Guid? selected;
    readonly TextBox codeBox = new() { MaxLength = 20, FontFamily = Res<FontFamily>("Mono") };
    readonly Button joinButton = new() { Content = "들어가기", Classes = { "primary" } };
    readonly TextBlock joinError = new() { Classes = { "error" }, IsVisible = false };
    readonly TextBlock joinNote = new() { Classes = { "small", "wrap" }, Text = "코드가 맞습니다. 방에 있는 기기에서 “허용”을 누르면 들어갑니다.", IsVisible = false };
    readonly StackPanel joinPanel;
    Guid? removing;
    bool joining;
    IReadOnlyList<NearbyRoom> shownRooms = [];
    ClipStamp? copiedRow;

    public MainWindow() : this(null!, _ => { }) { }

    public MainWindow(ClipSession session, Action<ClipContent> putOnClipboard)
    {
        this.session = session;
        this.putOnClipboard = putOnClipboard;
        InitializeComponent();

        Avalonia.Automation.AutomationProperties.SetName(codeBox, "초대 코드");
        Grid.SetColumn(joinButton, 1);
        joinPanel = new StackPanel
        {
            Spacing = 8, Margin = new Thickness(16, 4, 16, 16),
            Children = { new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 8, Children = { codeBox, joinButton } }, joinNote, joinError },
        };

        RoomName.Text = $"{Environment.UserName}의 방";
        Create.Click += async (_, _) => await CreateRoom();
        RoomName.KeyDown += async (_, e) => { if (e.Key == Key.Enter) await CreateRoom(); };
        joinButton.Click += async (_, _) => await Join();
        codeBox.KeyDown += async (_, e) => { if (e.Key == Key.Enter) await Join(); };
        codeBox.TextChanged += (_, _) => { joinError.IsVisible = false; joinButton.IsEnabled = !joining && CodeComplete; };
        // The last character is as good as a click.
        codeBox.PropertyChanged += (_, e) => { if (e.Property == TextBox.TextProperty && CodeComplete) Dispatcher.UIThread.Post(async () => await Join()); };
        joinButton.IsEnabled = false;

        ShowAddress.Click += (_, _) => { AddressPanel.IsVisible = !AddressPanel.IsVisible; if (AddressPanel.IsVisible) Address.Focus(); };
        FindAddress.Click += (_, _) => Find();
        Address.KeyDown += (_, e) => { if (e.Key == Key.Enter) Find(); };

        OpenInvite.Click += async (_, _) => await ShowInvite(false);
        CloseInvite.Click += (_, _) => session.EndInvite();
        KeepOpen.Click += async (_, _) => await ShowInvite(KeepOpen.IsChecked == true);

        Pause.Click += (_, _) => session.SetPaused(!session.Paused);
        LeaveRoom.Click += (_, _) => session.Leave();
        OpenSettings.Click += (_, _) => ShowSettings(true);
        Back.Click += (_, _) => ShowSettings(false);
        SaveName.Click += (_, _) => { session.Rename(DeviceName.Text ?? ""); DeviceName.Text = session.Node.DeviceName; };
        Autostart.IsVisible = OperatingSystem.IsWindows();
        Autostart.IsCheckedChanged += (_, _) => { if (OperatingSystem.IsWindows()) Startup.Set(Autostart.IsChecked == true); };

        VersionText.Text = Updater.Current.ToString();
        CheckUpdate.Click += async (_, _) => await Check();
        InstallUpdate.Click += async (_, _) => await Install();

        clock = new DispatcherTimer(TimeSpan.FromSeconds(30), DispatcherPriority.Background, (_, _) => Refresh());
        Opened += (_, _) => clock.Start();
    }

    public bool ClipboardFailed { set => ClipboardError.IsVisible = value; }

    void ShowSettings(bool on)
    {
        inSettings = on;
        if (on)
        {
            DeviceName.Text = session.Node.DeviceName;
            LocalAddress.Text = ClipNode.LocalAddress ?? "네트워크에 연결되지 않음";
            if (OperatingSystem.IsWindows()) Autostart.IsChecked = Startup.IsOn;
        }
        Refresh();
    }

    async Task CreateRoom()
    {
        if (!Create.IsEnabled) return;
        Create.IsEnabled = false;
        CreateError.IsVisible = false;
        try { await session.CreateAsync(RoomName.Text ?? ""); }
        catch (Exception e) { CreateError.Text = "방을 만들지 못했습니다: " + e.Message; CreateError.IsVisible = true; }
        finally { Create.IsEnabled = true; }
    }

    async Task ShowInvite(bool standing)
    {
        OpenInvite.IsEnabled = KeepOpen.IsEnabled = false;
        try { await session.InviteAsync(standing); }
        finally { OpenInvite.IsEnabled = KeepOpen.IsEnabled = true; }
    }

    NearbyRoom? Selected => shownRooms.FirstOrDefault(r => r.Invite == selected);
    bool CodeComplete => Selected is { } room && InviteCode.IsComplete(codeBox.Text ?? "", room);

    async Task Join()
    {
        var code = codeBox.Text ?? "";
        if (joining || !CodeComplete || Selected is not { } target) return;
        joining = true;
        joinButton.IsEnabled = false;
        joinButton.Content = "확인 중…";
        joinError.IsVisible = false;
        JoinResult? result = null;
        var problem = "";
        try { result = await session.JoinAsync(target, code); }
        catch (Exception e) { problem = "오류가 나서 들어가지 못했습니다: " + e.Message; }
        joining = false;
        joinButton.Content = "들어가기";
        joinNote.IsVisible = false;
        if (result == JoinResult.Joined)
        {
            selected = null;
            codeBox.Text = "";
        }
        else
        {
            joinError.Text = result switch
            {
                JoinResult.WrongCode => "코드가 맞지 않습니다. 방에 있는 기기의 화면에서 다시 확인해 주세요.",
                JoinResult.Unreachable => "방의 기기와 연결하지 못했습니다. 그 기기가 켜져 있는지, 방화벽이 ClipRoom을 막지 않는지 확인해 주세요.",
                JoinResult.Refused => "방에 있는 기기에서 거절했습니다.",
                JoinResult.NoAnswer => "방에 있는 기기에서 아무도 “허용”을 누르지 않았습니다. 다시 시도해 주세요.",
                _ => problem,
            };
            joinError.IsVisible = true;
            joinButton.IsEnabled = true;
        }
        Refresh();
    }

    readonly Updater updater = new("ClipRoom.exe");
    bool installing;
    public event Action? Quit;

    async Task Check()
    {
        CheckUpdate.IsEnabled = false;
        VersionText.Text = $"{Updater.Current} · 확인 중…";
        string result;
        try { result = await session.CheckForUpdate(updater) is { } found ? $"새 버전 {found.Version}이 있습니다" : "최신 버전입니다"; }
        catch (InvalidDataException e) { result = e.Message; }
        catch (Exception) { result = "확인하지 못했습니다"; }
        VersionText.Text = $"{Updater.Current} · {result}";
        CheckUpdate.IsEnabled = true;
    }

    async Task Install()
    {
        if (installing || session.Newer is not { } update) return;
        installing = true;
        InstallUpdate.IsEnabled = false;
        try
        {
            await SelfUpdate.InstallAsync(updater, update, percent => Dispatcher.UIThread.Post(() => UpdateNote.Text = $"받는 중 {percent}%"));
            Quit?.Invoke();
        }
        catch (Exception e)
        {
            UpdateNote.Text = $"업데이트하지 못했습니다: {e.Message}";
            InstallUpdate.IsEnabled = true;
        }
        installing = false;
    }

    void Find()
    {
        var ok = session.SetAddress(Address.Text ?? "");
        AddressNote.Text = ok ? "찾는 중입니다. 찾으면 위 목록에 나타납니다." : "192.168.0.10 같은 형식으로 입력해 주세요.";
        AddressNote.Foreground = Res<IBrush>(ok ? "Muted" : "Danger");
        AddressNote.IsVisible = true;
    }

    public void Refresh()
    {
        if (session is null) return;
        var room = session.Node.Room;
        Settings.IsVisible = Back.IsVisible = inSettings;
        OpenSettings.IsVisible = Brand.IsVisible = !inSettings;
        TopTitle.Text = inSettings ? "설정" : "ClipRoom";
        Lobby.IsVisible = !inSettings && room is null;
        Inside.IsVisible = !inSettings && room is not null;
        UpdateCard.IsVisible = session.Newer is not null;
        if (session.Newer is { } update && !installing && InstallUpdate.IsEnabled)
        {
            UpdateTitle.Text = $"새 버전 {update.Version}이 나왔습니다";
            UpdateNote.Text = "잠깐 꺼졌다가 새 버전으로 다시 켜집니다.";
        }
        RefreshGuests();
        if (room is null) RefreshLobby(); else RefreshRoom(room);
    }

    public void ShowGuests() => Scroll.ScrollToHome();

    IReadOnlyList<Guest> shownGuests = [];

    void RefreshGuests()
    {
        var now = session.Node.Guests;
        // The buttons must not be swapped under the pointer.
        if (now.SequenceEqual(shownGuests)) return;
        shownGuests = now;
        Guests.Children.Clear();
        foreach (var g in now)
        {
            var refuse = new Button { Content = "거절", HorizontalAlignment = HorizontalAlignment.Stretch };
            var allow = new Button { Content = "허용", Classes = { "primary" }, HorizontalAlignment = HorizontalAlignment.Stretch };
            refuse.Click += (_, _) => session.Answer(g.Id, false);
            allow.Click += (_, _) => session.Answer(g.Id, true);
            Grid.SetColumn(allow, 1);
            Guests.Children.Add(new Border
            {
                Classes = { "card" }, Padding = new Thickness(16),
                Child = new StackPanel
                {
                    Spacing = 12,
                    Children =
                    {
                        RowBody(Glyph(g.Platform == "android" ? "IconPhone" : "IconWindow", 20, "Highlight"), g.Name, "방에 들어오려고 합니다", null),
                        new TextBlock { Classes = { "small", "wrap" }, Text = "모르는 기기면 거절하세요. 거절하면 초대도 닫힙니다." },
                        new Grid { ColumnDefinitions = new("*,*"), ColumnSpacing = 8, Children = { refuse, allow } },
                    },
                },
            });
        }
        Guests.IsVisible = now.Count > 0;
    }

    void RefreshLobby()
    {
        EvictedCard.IsVisible = session.EvictedFrom is not null;
        EvictedText.Text = $"“{session.EvictedFrom}” 방에서 내보내졌습니다. 다시 들어가려면 새 초대가 필요합니다.";
        joinNote.IsVisible = joining && session.Node.WaitingForAnswer;
        // While a code is checked the list must not move under the user.
        if (joining) return;
        shownRooms = session.Node.NearbyRooms;
        if (shownRooms.All(r => r.Invite != selected)) selected = null;
        LobbyTitle.Text = shownRooms.Count == 0 ? "주변에서 방을 찾고 있습니다" : $"주변에 방이 {shownRooms.Count}개 있습니다";
        var other = session.Node.OtherVersionNearby;
        LobbyHint.Text = other ? "다른 버전의 ClipRoom을 쓰는 기기가 주변에 있습니다. 버전이 다르면 서로 보이지 않으니, 모든 기기를 업데이트해 주세요." : "같은 와이파이의 다른 기기에서 방을 만들거나 “기기 초대”를 누르면 여기에 나타납니다.";
        LobbyHint.Classes.Set("warn", other);
        LobbyHint.IsVisible = shownRooms.Count == 0 || other;
        RoomsCard.IsVisible = shownRooms.Count > 0;

        var hadFocus = codeBox.IsFocused;
        Rooms.Children.Clear();
        foreach (var r in shownRooms)
        {
            var row = Row(Glyph("IconWindow", 20, "Muted"), r.Name, $"{r.Host}에서 초대 중", first: Rooms.Children.Count == 0);
            row.Click += (_, _) =>
            {
                if (selected == r.Invite) return;
                selected = r.Invite;
                codeBox.Text = "";
                codeBox.PlaceholderText = $"초대 코드 {r.CodeLength}자리";
                joinError.IsVisible = false;
                RefreshLobby();
                Dispatcher.UIThread.Post(() => codeBox.Focus());
            };
            Rooms.Children.Add(row);
            if (r.Invite == selected) Rooms.Children.Add(joinPanel);
        }
        if (hadFocus) codeBox.Focus();
    }

    void RefreshRoom(Room room)
    {
        var members = session.Node.Members;
        var paused = session.Paused;
        RoomTitle.Text = room.Name;
        var (color, text) = paused ? ("Warning", "공유 일시정지")
            : members.Count == 0 ? ("Warning", "다른 기기를 기다리는 중")
            : ("Positive", $"기기 {members.Count + 1}대가 클립보드를 공유하는 중");
        Status.Background = Res<IBrush>(color + "Tint");
        StatusDot.Fill = StatusText.Foreground = Res<IBrush>(color);
        StatusText.Text = text;
        RefreshInvite();
        // Yellow marks the one thing to look at: the code, as long as nobody else is here.
        Code.Foreground = Res<IBrush>(members.Count == 0 ? "Highlight" : "Text");
        Pause.Content = paused ? "다시 공유" : "일시정지";

        Devices.Children.Clear();
        Devices.Children.Add(DeviceRow(session.Node.DeviceName, "이 기기", "windows", true, null));
        foreach (var d in session.Node.Devices)
        {
            var sure = removing == d.Id;
            var remove = new Button { Classes = { sure ? "danger" : "plain" }, Content = sure ? "정말 내보내기" : "내보내기", VerticalAlignment = VerticalAlignment.Center };
            remove.Click += (_, _) => RemoveDevice(d.Id);
            Avalonia.Automation.AutomationProperties.SetName(remove, $"{d.Name} {remove.Content}");
            Devices.Children.Add(DeviceRow(d.Name, sure ? "다시 초대해야 들어올 수 있습니다" : d.Connected ? "연결됨" : "연결 안 됨", d.Platform, false, remove));
        }

        var history = session.Node.History;
        NoClips.IsVisible = history.Count == 0;
        ClipsCard.IsVisible = history.Count > 0;
        Clips.Children.Clear();
        foreach (var clip in history)
        {
            var done = copiedRow == clip.Stamp;
            var row = Row(Picture(clip.Content), clip.Content.Preview(),
                $"{clip.OriginName} · {Ago(clip.At)}", Clips.Children.Count == 0, done ? "IconCheck" : "IconCopy");
            ToolTip.SetTip(row, "다시 복사");
            row.Click += (_, _) => CopyAgain(clip);
            Clips.Children.Add(row);
        }
    }

    /// <summary>The first click asks, the second one does it.</summary>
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
            DispatcherTimer.RunOnce(() => { if (removing == id) { removing = null; Refresh(); } }, TimeSpan.FromSeconds(5));
        }
        Refresh();
    }

    string? shownTicket;

    void RefreshInvite()
    {
        var invite = session.Node.Invite;
        var ticket = session.Node.Ticket;
        OpenInvite.IsVisible = invite is null;
        InviteCard.IsVisible = invite is not null;
        if (invite is null || ticket is null) { shownTicket = null; return; }
        if (shownTicket != ticket.ToString())
        {
            shownTicket = ticket.ToString();
            Qr.Cells = ticket.Qr();
        }
        Code.Text = InviteCode.Format(invite.Code);
        KeepOpen.IsChecked = invite.Standing;
        InviteNote.Text = invite.Until is { } until
            ? $"{Math.Max(1, (int)Math.Ceiling((until - DateTimeOffset.Now).TotalMinutes))}분 뒤 저절로 닫힙니다. 들어온 기기는 그대로 남습니다."
            : "닫을 때까지 같은 코드를 쓸 수 있고, 새 기기는 여기서 허용해야 들어옵니다. 열려 있는 동안 같은 와이파이의 누구나 방 이름과 이 기기 이름을 볼 수 있습니다.";
    }

    static readonly ConditionalWeakTable<ClipContent, Bitmap> thumbnails = [];

    Control Picture(ClipContent content)
    {
        if (content.Kind == ClipKind.Text) return Glyph("IconText", 20, "Muted");
        if (thumbnails.TryGetValue(content, out var small))
            return new Border
            {
                Width = 40, Height = 40, CornerRadius = new CornerRadius(4), ClipToBounds = true,
                Child = new Image { Source = small, Stretch = Stretch.UniformToFill },
            };
        // Decoded once in the background; the row shows an icon until then.
        Task.Run(() =>
        {
            try { thumbnails.AddOrUpdate(content, Bitmap.DecodeToWidth(new MemoryStream(content.Data), 120)); }
            catch (Exception) { return; }
            Dispatcher.UIThread.Post(Refresh);
        });
        return Glyph("IconImage", 20, "Muted");
    }

    void CopyAgain(Clip clip)
    {
        putOnClipboard(clip.Content);
        session.Copied(clip.Content);
        // A clip copied again becomes a new one at the top: show the tick there.
        copiedRow = session.Node.Latest?.Stamp;
        Refresh();
        DispatcherTimer.RunOnce(() => { copiedRow = null; Refresh(); }, TimeSpan.FromSeconds(1.5));
    }

    static string Ago(DateTimeOffset at)
    {
        var passed = DateTimeOffset.Now - at;
        return passed.TotalMinutes < 1 ? "방금" : passed.TotalHours < 1 ? $"{(int)passed.TotalMinutes}분 전"
            : passed.TotalDays < 1 ? $"{(int)passed.TotalHours}시간 전" : at.LocalDateTime.ToString("M월 d일");
    }

    static Border DeviceRow(string name, string note, string platform, bool first, Control? end) => new()
    {
        MinHeight = 48, Padding = new Thickness(16, 8),
        BorderBrush = Res<IBrush>("LineQuiet"), BorderThickness = new Thickness(0, first ? 0 : 1, 0, 0),
        Child = RowBody(Glyph(platform == "android" ? "IconPhone" : "IconWindow", 20, "Muted"), name, note, end),
    };

    static Button Row(Control icon, string title, string note, bool first, string? action = null)
    {
        Control? end = action is null ? null : Glyph(action, 16, action == "IconCheck" ? "Positive" : "Faint");
        var row = new Button { Classes = { "row" }, Content = RowBody(icon, title, note, end) };
        if (!first) { row.BorderThickness = new Thickness(0, 1, 0, 0); row.BorderBrush = Res<IBrush>("LineQuiet"); }
        Avalonia.Automation.AutomationProperties.SetName(row, $"{title}, {note}");
        return row;
    }

    static Grid RowBody(Control icon, string title, string? note, Control? end)
    {
        var words = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        words.Children.Add(new TextBlock { Text = title, TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 1 });
        if (note is not null) words.Children.Add(new TextBlock { Text = note, Classes = { "small" }, TextTrimming = TextTrimming.CharacterEllipsis });
        var grid = new Grid { ColumnDefinitions = new("Auto,*,Auto"), ColumnSpacing = 12, Children = { icon, words } };
        Grid.SetColumn(words, 1);
        if (end is not null) { Grid.SetColumn(end, 2); grid.Children.Add(end); }
        return grid;
    }

    static Viewbox Glyph(string key, double size, string color) => new()
    {
        Width = size, Height = size, VerticalAlignment = VerticalAlignment.Center,
        Child = new Avalonia.Controls.Shapes.Path { Classes = { "icon" }, Data = Res<Geometry>(key), Stroke = Res<IBrush>(color) },
    };

    static T Res<T>(string key) => (T)Application.Current!.FindResource(key)!;
}
