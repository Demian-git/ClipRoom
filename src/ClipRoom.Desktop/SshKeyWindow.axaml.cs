using Avalonia.Controls;
using ClipRoom.Core;

namespace ClipRoom.Desktop;

public partial class SshKeyWindow : Window
{
    readonly SshKeyType[] types = Enum.GetValues<SshKeyType>();
    bool busy;

    /// <summary>The private key file, once it is saved.</summary>
    public string? Saved { get; private set; }

    public SshKeyWindow() : this(_ => { }) { }

    public SshKeyWindow(Action<ClipContent> copy)
    {
        InitializeComponent();
        Kind.ItemsSource = types.Select(SshKey.LabelOf).ToArray();
        Kind.SelectionChanged += (_, _) =>
        {
            if (Kind.SelectedIndex >= 0) Description.Text = SshKey.DescriptionOf(types[Kind.SelectedIndex]);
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
        var comment = Comment.Text ?? "";
        Problem.IsVisible = Form.IsEnabled = false;
        busy = true;
        Generate.Content = "만드는 중…";
        try
        {
            var (path, line, fingerprint) = await Task.Run(() =>
            {
                var key = SshKey.Generate(type, comment, secret);
                try { return (AccountKeys.Save(AccountKeys.Folder, key), key.PublicLine, key.Fingerprint); }
                finally { key.Forget(); }
            });
            Saved = path;
            Heading.Text = "SSH 키를 저장했습니다";
            Summary.Text = $"{SshKey.LabelOf(type)} · {(secret.Length > 0 ? "암호 있음" : "암호 없음")}";
            PrivatePath.Text = path;
            PublicPath.Text = path + ".pub";
            Fingerprint.Text = fingerprint;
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
