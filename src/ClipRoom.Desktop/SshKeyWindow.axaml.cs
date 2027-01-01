using Avalonia.Controls;
using ClipRoom.Core;

namespace ClipRoom.Desktop;

public partial class SshKeyWindow : Window
{
    readonly SshKeyType[] types = Enum.GetValues<SshKeyType>();
    readonly string deviceName;
    bool busy;

    public SshKeyWindow() : this(_ => { }, "") { }

    public SshKeyWindow(Action<ClipContent> copy, string deviceName)
    {
        this.deviceName = deviceName;
        InitializeComponent();
        KeyName.TextChanged += (_, _) => Explain();
        Kind.ItemsSource = types.Select(SshKey.LabelOf).ToArray();
        Kind.SelectionChanged += (_, _) =>
        {
            if (Kind.SelectedIndex >= 0) Description.Text = SshKey.DescriptionOf(types[Kind.SelectedIndex]);
            Explain();
        };
        Kind.SelectedIndex = 0;
        try { Location.Text = AccountKeys.Folder; }
        catch (IOException e) { Error(e.Message); Generate.IsEnabled = false; }
        Generate.Click += async (_, _) => await Make(copy);
        Done.Click += (_, _) => Close();
        Closing += (_, e) =>
        {
            if (busy && e.CloseReason == WindowCloseReason.WindowClosing) e.Cancel = true;
        };
    }

    string Chosen => (KeyName.Text ?? "").Trim();

    /// <summary>The device and the key: tells on the server which line belongs to which device.</summary>
    string DefaultComment => Chosen.Length > 0 && deviceName.Length > 0 ? $"{deviceName}-{Chosen}" : Chosen;

    void Explain()
    {
        Comment.PlaceholderText = DefaultComment.Length > 0 ? DefaultComment : "예: my-pc";
        NameNote.Text = Chosen.Length > 0
            ? $"{Chosen}, {Chosen}.pub 파일로 저장합니다."
            : Kind.SelectedIndex >= 0 ? $"파일 이름이 됩니다. 비워 두면 {SshKey.FileNameOf(types[Kind.SelectedIndex])}이고, 이미 있으면 번호를 붙입니다." : "";
    }

    /// <summary>The server that was entered, null if none; throws with what is missing.</summary>
    SshServer? Server(string name)
    {
        var (address, user, port) = ((Address.Text ?? "").Trim(), (User.Text ?? "").Trim(), (Port.Text ?? "").Trim());
        if (address.Length + user.Length + port.Length == 0) return null;
        if (name.Length == 0) throw new IOException("서버를 추가하려면 이름을 입력하세요. 접속할 때 ssh 뒤에 쓰는 이름입니다.");
        if (address.Length == 0) throw new IOException("서버 주소를 입력하세요.");
        if (user.Length == 0) throw new IOException("서버 사용자 이름을 입력하세요.");
        int? number = port.Length == 0 ? null : int.TryParse(port, out var n) ? n : 0;
        return new(name, address, user, number);
    }

    void Error(string message)
    {
        Problem.Text = message;
        Problem.IsVisible = true;
    }

    async Task Make(Action<ClipContent> copy)
    {
        if (busy || Kind.SelectedIndex < 0) return;
        var secret = Passphrase.Text ?? "";
        if (secret != (Confirmation.Text ?? ""))
        {
            Error("암호가 일치하지 않습니다.");
            Confirmation.Focus();
            return;
        }
        var type = types[Kind.SelectedIndex];
        var name = Chosen;
        var comment = string.IsNullOrWhiteSpace(Comment.Text) ? DefaultComment : Comment.Text;
        SshServer? server;
        try
        {
            server = Server(name);
            if (name.Length > 0) AccountKeys.CheckFree(AccountKeys.Folder, name, server);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Error(e.Message); return; }
        Problem.IsVisible = Form.IsEnabled = false;
        busy = true;
        Generate.Content = "만드는 중…";
        try
        {
            var (path, line, fingerprint) = await Task.Run(() =>
            {
                var key = SshKey.Generate(type, comment, secret);
                try { return (name.Length > 0 ? AccountKeys.SaveAs(AccountKeys.Folder, key, name, server) : AccountKeys.Save(AccountKeys.Folder, key), key.PublicLine, key.Fingerprint); }
                finally { key.Forget(); }
            });
            Heading.Text = "SSH 키를 저장했습니다";
            Summary.Text = $"{SshKey.LabelOf(type)} · {(secret.Length > 0 ? "암호 있음" : "암호 없음")}";
            PrivatePath.Text = path;
            PublicPath.Text = path + ".pub";
            Fingerprint.Text = fingerprint;
            Connect.IsVisible = server is not null;
            Command.Text = $"ssh {server?.Alias}";
            CopyPublic.Click += (_, _) =>
            {
                copy(ClipContent.FromText(line));
                CopyPublic.Content = "공개키를 복사했습니다";
            };
            Form.IsVisible = false;
            Result.IsVisible = true;
        }
        catch (Exception e) { Error($"키를 만들거나 저장하지 못했습니다. {e.Message}"); }
        finally
        {
            Passphrase.Text = Confirmation.Text = "";
            busy = false;
            Form.IsEnabled = true;
            Generate.Content = "키 만들고 저장";
        }
    }
}
