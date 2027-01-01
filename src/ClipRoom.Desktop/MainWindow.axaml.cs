using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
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
        AddHandler(KeyDownEvent, PasteFiles, RoutingStrategies.Tunnel);

        OpenInvite.Click += async (_, _) => await ShowInvite(false);
        CloseInvite.Click += (_, _) => session.EndInvite();
        KeepOpen.Click += async (_, _) => await ShowInvite(KeepOpen.IsChecked == true);

        Pause.Click += (_, _) => session.SetPaused(!session.Paused);
        LeaveRoom.Click += (_, _) => session.Leave();
        OpenSettings.Click += (_, _) => ShowSettings(true);
        AddSshKey.Click += async (_, _) => await ChooseSshKeys();
        MakeSshKey.Click += async (_, _) =>
        {
            var maker = new SshKeyWindow(putOnClipboard);
            await maker.ShowDialog(this);
            if (maker.Saved is { } path) RegisterSshKeys([path]);
        };
        // The files may have changed while another program was in front.
        Activated += (_, _) => { if (inSettings) RefreshSshKeys(); };
        Back.Click += (_, _) => ShowSettings(false);
        SaveName.Click += (_, _) => { session.Rename(DeviceName.Text ?? ""); DeviceName.Text = session.Node.DeviceName; };
        Autostart.IsVisible = OperatingSystem.IsWindows();
        Autostart.IsCheckedChanged += (_, _) => { if (OperatingSystem.IsWindows()) Startup.Set(Autostart.IsChecked == true); };

        OpenFilesFolder.Click += (_, _) => { Directory.CreateDirectory(FilesFolder); FileDrop.Reveal(FilesFolder); };
        ChangeFilesFolder.Click += async (_, _) => await ChooseFilesFolder();
        ResetFilesFolder.Click += (_, _) => { session.SetFilesFolder(null); ShowSettings(true); };

        CancelShare.Click += (_, _) => { sharing = null; Refresh(); };
        CopyLog.Click += (_, _) =>
        {
            putOnClipboard(ClipContent.FromText(session.Node.Log.ToString()));
            CopyLog.Content = "복사했습니다";
            DispatcherTimer.RunOnce(() => CopyLog.Content = "연결 기록 복사", TimeSpan.FromSeconds(1.5));
        };
        VersionText.Text = Updater.Current.ToString();
        CheckUpdate.Click += async (_, _) => await Check();
        InstallUpdate.Click += async (_, _) => await Install();

        clock = new DispatcherTimer(TimeSpan.FromSeconds(30), DispatcherPriority.Background, (_, _) => { if (IsVisible) Refresh(); });
        Opened += (_, _) => clock.Start();
    }

    public bool ClipboardFailed { set => ClipboardError.IsVisible = value; }

    /// <summary>Where received files go now.</summary>
    public string FilesFolder => session.FilesFolder is { Length: > 0 } chosen ? chosen : FileDrop.DefaultFolder();

    async Task ChooseFilesFolder()
    {
        var start = Directory.Exists(FilesFolder) ? await StorageProvider.TryGetFolderFromPathAsync(new Uri(FilesFolder)) : null;
        var picked = await StorageProvider.OpenFolderPickerAsync(new Avalonia.Platform.Storage.FolderPickerOpenOptions
        {
            Title = "받은 파일을 저장할 폴더", AllowMultiple = false, SuggestedStartLocation = start,
        });
        if (picked.FirstOrDefault()?.TryGetLocalPath() is { } path)
        {
            session.SetFilesFolder(path == FileDrop.DefaultFolder() ? null : path);
            ShowSettings(true);
        }
    }

    void ShowSettings(bool on)
    {
        inSettings = on;
        if (on)
        {
            DeviceName.Text = session.Node.DeviceName;
            LocalAddress.Text = ClipNode.LocalAddress ?? "네트워크에 연결되지 않음";
            if (OperatingSystem.IsWindows()) Autostart.IsChecked = Startup.IsOn;
            FilesFolderText.Text = FilesFolder;
            ToolTip.SetTip(FilesFolderText, FilesFolder);
            ResetFilesFolder.IsVisible = session.FilesFolder is not null;
            SshKeyError.IsVisible = false;
            RefreshSshKeys();
        }
        Refresh();
    }

    async Task ChooseSshKeys()
    {
        string? folder = null;
        try { folder = AccountKeys.Folder; } catch (IOException) { /* the dialog opens elsewhere */ }
        var picked = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "등록할 SSH 키 (비밀키나 .pub 파일)", AllowMultiple = true,
            SuggestedStartLocation = Directory.Exists(folder) ? await StorageProvider.TryGetFolderFromPathAsync(new Uri(folder)) : null,
        });
        if (picked.Count > 0) RegisterSshKeys(picked.Select(f => f.TryGetLocalPath()).OfType<string>());
    }

    void RegisterSshKeys(IEnumerable<string> paths)
    {
        var same = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var keys = paths.Select(AccountKeys.Read).ToList();
        var unreadable = keys.Where(k => k.PublicLine is null).Select(k => k.Name + ".pub").Distinct().ToList();
        var known = session.SshKeys;
        var all = known.Concat(keys.Where(k => k.PublicLine is not null).Select(k => k.Path)).Distinct(same).ToList();
        if (all.Count > known.Count) session.SetSshKeys(all);
        SshKeyError.Text = $"등록하지 못했습니다. 키와 같은 폴더에 올바른 공개키 파일이 있어야 합니다: {string.Join(", ", unreadable)}";
        SshKeyError.IsVisible = unreadable.Count > 0;
        RefreshSshKeys();
    }

    void RefreshSshKeys()
    {
        SshKeys.Children.Clear();
        foreach (var key in session.SshKeys.Select(AccountKeys.Read))
        {
            var remove = new Button { Classes = { "plain" }, Content = "빼기", VerticalAlignment = VerticalAlignment.Center };
            ToolTip.SetTip(remove, "목록에서만 뺍니다. 키 파일은 그대로 있습니다.");
            Avalonia.Automation.AutomationProperties.SetName(remove, $"{key.Name} 목록에서 빼기");
            remove.Click += (_, _) => { session.SetSshKeys(session.SshKeys.Where(p => p != key.Path)); RefreshSshKeys(); };
            var end = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Children = { remove } };
            if (key.PublicLine is { } line)
            {
                var copy = new Button { Content = "공개키 복사", MinWidth = 120, VerticalAlignment = VerticalAlignment.Center };
                Avalonia.Automation.AutomationProperties.SetName(copy, $"{key.Name} 공개키 복사");
                copy.Click += (_, _) =>
                {
                    putOnClipboard(ClipContent.FromText(line));
                    copy.Content = "복사했습니다";
                    DispatcherTimer.RunOnce(() => copy.Content = "공개키 복사", TimeSpan.FromSeconds(1.5));
                };
                end.Children.Add(copy);
            }
            var note = key.PublicLine is null ? "공개키 파일이 없습니다" : string.IsNullOrEmpty(key.Comment) ? key.Type! : $"{key.Type} · {key.Comment}";
            var row = new Border
            {
                MinHeight = 56, Padding = new Thickness(16, 8, 8, 8), Background = Brushes.Transparent,
                BorderBrush = Res<IBrush>("LineQuiet"), BorderThickness = new Thickness(0, SshKeys.Children.Count == 0 ? 0 : 1, 0, 0),
                Child = RowBody(null, key.Name, note, end),
            };
            ToolTip.SetTip(row, key.Fingerprint is null ? key.Path : $"{key.Path}\n{key.Fingerprint}");
            SshKeys.Children.Add(row);
        }
        SshKeysCard.IsVisible = SshKeys.Children.Count > 0;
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
        RefreshShare();
        if (room is null) RefreshLobby(); else RefreshRoom(room);
    }

    public void ShowTop() => Scroll.ScrollToHome();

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
            : members.Count == 0 && session.Node.OtherVersionNearby ? ("Warning", "다른 버전 감지 · 모든 기기를 업데이트하세요")
            : members.Count == 0 ? ("Warning", "다른 기기를 기다리는 중")
            : ("Positive", $"기기 {members.Count + 1}대가 클립보드를 공유하는 중");
        Status.Background = Res<IBrush>(color + "Tint");
        StatusDot.Fill = StatusText.Foreground = Res<IBrush>(color);
        StatusText.Text = text;
        RefreshInvite();
        // Yellow marks the one thing to look at: the code, as long as nobody else is here.
        Code.Foreground = Res<IBrush>(members.Count == 0 ? "Highlight" : "Text");
        Pause.Content = paused ? "다시 공유" : "일시정지";

        RefreshDevices();
        RefreshFiles();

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

    string shownDevices = "";
    /// <summary>Reads the files copied in Explorer; null where there is no Windows clipboard.</summary>
    public Func<Task<List<string>>>? CopiedFiles { get; set; }
    (RoomDevice Device, Action<bool> Lit)? pointed;

    void RefreshDevices()
    {
        var devices = session.Node.Devices;
        // Rebuilt only when something shown changes: rows must not be replaced under a drag.
        var key = string.Join('|', devices.Select(d => $"{d.Id}{d.Name}{d.Connected}{d.Relayed}{d.TakesFiles}")) + removing + session.Node.DeviceName;
        if (key == shownDevices) return;
        shownDevices = key;
        Devices.Children.Clear();
        Devices.Children.Add(DeviceRow(session.Node.DeviceName, "이 기기", "windows", true, null));
        foreach (var d in devices)
        {
            var sure = removing == d.Id;
            var remove = new Button { Classes = { sure ? "danger" : "plain" }, Content = sure ? "정말 내보내기" : "내보내기", VerticalAlignment = VerticalAlignment.Center };
            remove.Click += (_, _) => RemoveDevice(d.Id);
            Avalonia.Automation.AutomationProperties.SetName(remove, $"{d.Name} {remove.Content}");
            var note = sure ? "다시 초대해야 들어올 수 있습니다"
                : !d.Connected ? "연결 안 됨"
                : d.Relayed ? "연결됨 · 다른 기기를 거쳐서"
                : d.TakesFiles ? "연결됨" : "연결됨 · 업데이트해야 파일을 받을 수 있습니다";
            var row = DeviceRow(d.Name, note, d.Platform, false, remove);
            if (d.Connected && d.TakesFiles)
            {
                // A background, even a clear one, makes the whole row a target, not only its words.
                row.Background = Brushes.Transparent;
                TakeDrops(row, d);
            }
            Devices.Children.Add(row);
        }
    }

    void TakeDrops(Border row, RoomDevice device)
    {
        DragDrop.SetAllowDrop(row, true);
        // The row is tinted in place: replacing it under the pointer would lose the drag.
        void Lit(bool on) => row.Background = on ? Res<IBrush>("PrimaryTint") : Brushes.Transparent;
        // Ctrl+V sends the copied files to the device under the pointer.
        row.PointerEntered += (_, _) => pointed = (device, Lit);
        row.PointerExited += (_, _) => { if (pointed?.Device.Id == device.Id) pointed = null; };
        row.DetachedFromVisualTree += (_, _) => { if (pointed?.Device.Id == device.Id) pointed = null; };
        void Over(object? _, DragEventArgs e)
        {
            var files = e.DataTransfer.Contains(DataFormat.File);
            e.DragEffects = files ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
            Lit(files);
        }
        row.AddHandler(DragDrop.DragEnterEvent, Over);
        row.AddHandler(DragDrop.DragOverEvent, Over);
        row.AddHandler(DragDrop.DragLeaveEvent, (_, _) => Lit(false));
        row.AddHandler(DragDrop.DropEvent, async (_, e) =>
        {
            Lit(false);
            e.Handled = true;
            var paths = (e.DataTransfer.TryGetFiles() ?? []).Select(f => f.TryGetLocalPath()).OfType<string>().ToList();
            await Send(device, paths);
        });
    }

    async void PasteFiles(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.V || e.KeyModifiers != KeyModifiers.Control || CopiedFiles is null || !Inside.IsEffectivelyVisible) return;
        var target = pointed;
        // A text box keeps its own paste, unless the pointer says where the files go.
        if (target is null && FocusManager?.GetFocusedElement() is TextBox) return;
        e.Handled = true;
        List<string> paths;
        try { paths = await CopiedFiles(); }
        catch (Exception) { paths = []; }
        if (target is not { } at)
        {
            if (paths.Count > 0) ShowFilesError("보낼 기기 위에 마우스를 올린 채로 Ctrl+V를 누르세요.");
            return;
        }
        if (paths.Count == 0)
        {
            ShowFilesError("복사한 파일이 없습니다. 탐색기에서 파일이나 폴더를 복사한 뒤 다시 누르세요.");
            return;
        }
        at.Lit(true);
        DispatcherTimer.RunOnce(() => at.Lit(false), TimeSpan.FromMilliseconds(400));
        await Send(at.Device, paths);
    }

    void ShowFilesError(string text)
    {
        FilesError.Text = text;
        FilesError.IsVisible = true;
    }

    // Picked in Explorer, waiting for a device to go to.
    List<string>? sharing;
    string? shownShare;

    /// <summary>Files picked with Explorer's right-click entry: sent at once when there is only one device they can go to.</summary>
    public async Task Share(List<string> paths)
    {
        inSettings = false;
        if (session.Node.Devices is [{ Connected: true, TakesFiles: true } only])
        {
            sharing = null;
            await Send(only, paths);
            FilesError.BringIntoView();
            FilesCard.BringIntoView();
            return;
        }
        sharing = paths;
        Refresh();
        ShowTop();
    }

    void RefreshShare()
    {
        ShareCard.IsVisible = sharing is not null;
        if (sharing is not { } paths) { shownShare = null; return; }
        var to = session.Node.Devices.Where(d => d is { Connected: true, TakesFiles: true }).ToList();
        // The buttons must not be swapped under the pointer.
        var key = string.Join('|', to.Select(d => $"{d.Id}{d.Name}")) + (session.Node.Room is null) + string.Join('|', paths);
        if (key == shownShare) return;
        shownShare = key;
        var first = System.IO.Path.GetFileName(System.IO.Path.TrimEndingDirectorySeparator(paths[0]));
        ShareTitle.Text = paths.Count == 1 ? first : $"{first} 외 {paths.Count - 1}개";
        ShareNote.Text = session.Node.Room is null ? "먼저 방에 들어가야 보낼 수 있습니다."
            : to.Count == 0 ? "연결된 기기가 없습니다. 연결되면 여기에 나타납니다." : "어느 기기로 보낼까요?";
        ShareTo.Children.Clear();
        foreach (var d in to)
        {
            var button = new Button { Content = d.Name, Classes = { "primary" }, HorizontalAlignment = HorizontalAlignment.Stretch };
            button.Click += async (_, _) => { sharing = null; await Send(d, paths); FilesCard.BringIntoView(); };
            ShareTo.Children.Add(button);
        }
    }

    async Task Send(RoomDevice device, List<string> paths)
    {
        FilesError.IsVisible = false;
        List<OutgoingFile> files;
        try { files = await Task.Run(() => FileDrop.Collect(paths)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { files = []; }
        var problem = files.Count == 0 ? "보낼 파일이 없습니다. 빈 폴더는 보내지 않습니다."
            : session.Node.SendFiles(device.Id, files) is null ? $"{device.Name}이(가) 연결되어 있지 않습니다." : null;
        FilesError.Text = problem ?? "";
        FilesError.IsVisible = problem is not null;
        Refresh();
    }

    void RefreshFiles()
    {
        var transfers = session.Node.Transfers;
        FilesCard.IsVisible = transfers.Count > 0;
        Files.Children.Clear();
        foreach (var t in transfers)
        {
            var size = ClipContent.FormatSize(t.Size);
            var (note, color) = t.State switch
            {
                TransferState.Running => ($"{(t.Incoming ? $"{t.PeerName}에게서 받는 중" : $"{t.PeerName}에게 보내는 중")} · {ClipContent.FormatSize(t.Done)} / {size}", "Muted"),
                TransferState.Done => ($"{(t.Incoming ? $"{t.PeerName}에게서 받음" : $"{t.PeerName}에게 보냄")} · {size} · {Ago(t.Started)}", "Muted"),
                TransferState.Canceled => ($"멈춤 · {t.Problem ?? "멈췄습니다"}", "Faint"),
                _ => ($"실패 · {t.Problem}", "Danger"),
            };
            Control? end = null;
            if (t.State == TransferState.Running)
            {
                var stop = new Button { Classes = { "plain" }, Content = "멈추기", VerticalAlignment = VerticalAlignment.Center };
                stop.Click += (_, _) => t.Cancel();
                end = stop;
            }
            else if (t.Incoming && t.Saved.Count > 0)
            {
                var open = new Button { Classes = { "plain" }, Content = "열기", VerticalAlignment = VerticalAlignment.Center };
                open.Click += (_, _) => FileDrop.Reveal(t.Saved[0]);
                end = open;
            }
            var body = RowBody(Glyph(t.Incoming ? "IconDown" : "IconUp", 20, t.State == TransferState.Running ? "Primary" : "Muted"), t.Describe(), note, end);
            ((TextBlock)((StackPanel)body.Children[1]).Children[1]).Foreground = Res<IBrush>(color);
            var content = new StackPanel { Spacing = 8, Children = { body } };
            if (t.State == TransferState.Running) content.Children.Add(new ProgressBar { Minimum = 0, Maximum = 100, Value = t.Percent });
            Files.Children.Add(new Border
            {
                MinHeight = 56, Padding = new Thickness(16, 8),
                BorderBrush = Res<IBrush>("LineQuiet"), BorderThickness = new Thickness(0, Files.Children.Count == 0 ? 0 : 1, 0, 0),
                Child = content,
            });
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

    static Grid RowBody(Control? icon, string title, string? note, Control? end)
    {
        var words = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        words.Children.Add(new TextBlock { Text = title, TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 1 });
        if (note is not null) words.Children.Add(new TextBlock { Text = note, Classes = { "small" }, TextTrimming = TextTrimming.CharacterEllipsis });
        var grid = new Grid { ColumnDefinitions = new("Auto,*,Auto"), ColumnSpacing = 12, Children = { words } };
        if (icon is not null) grid.Children.Insert(0, icon);
        Grid.SetColumn(words, icon is null ? 0 : 1);
        if (icon is null) Grid.SetColumnSpan(words, 2);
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
