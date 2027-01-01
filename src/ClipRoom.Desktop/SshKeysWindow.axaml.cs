using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using ClipRoom.Core;

namespace ClipRoom.Desktop;

/// <summary>The keys in the .ssh folder of this account, each with its public key to copy.</summary>
public partial class SshKeysWindow : Window
{
    readonly Action<ClipContent> copy;
    string? folder;

    public SshKeysWindow() : this(_ => { }, "") { }

    public SshKeysWindow(Action<ClipContent> copy, string deviceName)
    {
        this.copy = copy;
        InitializeComponent();
        try { Location.Text = folder = AccountKeys.Folder; }
        catch (IOException e) { Error(e.Message); Add.IsEnabled = false; }
        Add.Click += async (_, _) => await new SshKeyWindow(copy, deviceName).ShowDialog(this);
        // Also after the window for a new key closes, and after files were changed elsewhere.
        Activated += (_, _) => Load();
        Load();
    }

    void Error(string? message)
    {
        Problem.Text = message;
        Problem.IsVisible = message is not null;
    }

    void Load()
    {
        if (folder is null) return;
        IReadOnlyList<AccountKey> keys = [];
        string? problem = null;
        try { keys = AccountKeys.List(folder); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { problem = $"폴더를 읽지 못했습니다. {e.Message}"; }
        Error(problem);
        Empty.IsVisible = keys.Count == 0 && problem is null;
        Keys.Children.Clear();
        foreach (var key in keys) Keys.Children.Add(Card(key));
    }

    Border Card(AccountKey key)
    {
        var card = new StackPanel { Spacing = 12 };
        var words = new StackPanel { Spacing = 4 };
        words.Children.Add(new TextBlock { Classes = { "h4" }, Text = key.Name, TextTrimming = TextTrimming.CharacterEllipsis });
        foreach (var server in key.Servers)
            words.Children.Add(new SelectableTextBlock { Text = Describe(server), FontSize = 13, TextWrapping = TextWrapping.Wrap });
        var about = string.Join(" · ", new[] { key.Type, key.Comment }.Where(s => !string.IsNullOrEmpty(s)));
        if (about.Length > 0) words.Children.Add(new TextBlock { Classes = { "small" }, Text = about, TextTrimming = TextTrimming.CharacterEllipsis });
        if (!key.HasPrivate) words.Children.Add(new TextBlock { Classes = { "small", "warn", "wrap" }, Text = "이 폴더에 비밀키 파일이 없습니다." });
        card.Children.Add(words);

        if (key.PublicLine is { } line)
        {
            var text = new TextBlock
            {
                Text = line, FontFamily = (FontFamily)Application.Current!.FindResource("Mono")!, FontSize = 12, MaxLines = 2,
                TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.CharacterEllipsis
            };
            ToolTip.SetTip(text, key.Fingerprint);
            card.Children.Add(text);
            var button = new Button { Content = "공개키 복사", HorizontalAlignment = HorizontalAlignment.Stretch };
            AutomationProperties.SetName(button, $"{key.Name} 공개키 복사");
            button.Click += (_, _) =>
            {
                copy(ClipContent.FromText(line));
                button.Content = "복사했습니다";
                DispatcherTimer.RunOnce(() => button.Content = "공개키 복사", TimeSpan.FromSeconds(1.5));
            };
            card.Children.Add(button);
        }
        else card.Children.Add(new TextBlock { Classes = { "small", "wrap" }, Text = "공개키 파일(.pub)이 없어 복사할 수 없습니다." });
        return new Border { Classes = { "card" }, Padding = new Thickness(16), Child = card };
    }

    static string Describe(SshConfig.Block server)
    {
        var address = (server.User is null ? "" : server.User + "@") + (server.Address ?? server.Names[0]) + (server.Port is null or "22" ? "" : ":" + server.Port);
        return $"ssh {server.Names[0]}  →  {address}";
    }
}
