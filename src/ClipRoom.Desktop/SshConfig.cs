using System.Text;
using System.Text.RegularExpressions;

namespace ClipRoom.Desktop;

/// <summary>A server in the config file of ssh: "ssh <see cref="Alias"/>" connects to it.</summary>
internal sealed record SshServer(string Alias, string Address, string User, int? Port = null)
{
    /// <summary>What is wrong with it, or null. Nothing that could start another line or option gets into the file.</summary>
    public string? Problem() =>
        !Regex.IsMatch(Address, @"\A[A-Za-z0-9_:][A-Za-z0-9_.:-]*\z") ? "서버 주소에는 IP나 도메인만 넣으세요. 사용자와 포트는 따로 입력합니다."
        : !Regex.IsMatch(User, @"\A[\p{L}\p{N}_][\p{L}\p{N}_.@+-]*\z") ? "서버에 로그인할 사용자 이름을 확인하세요."
        : Port is < 1 or > 65535 ? "포트는 1에서 65535 사이 숫자로 입력하세요."
        : null;
}

/// <summary>Reads and extends the config file of ssh. What is already in it stays byte for byte.</summary>
internal static class SshConfig
{
    /// <summary>A Host block: its names and the values that matter here.</summary>
    public sealed record Block(string[] Names, string? Address, string? User, string? Port, string[] KeyFiles);

    public static IReadOnlyList<Block> Read(string folder)
    {
        var path = Path.Combine(folder, "config");
        return File.Exists(path) ? Parse(File.ReadAllText(path)) : [];
    }

    public static IReadOnlyList<Block> Parse(string text)
    {
        var blocks = new List<Block>();
        Block? block = null;
        void Done() { if (block is not null) blocks.Add(block); block = null; }
        foreach (var line in text.Split('\n'))
        {
            var (keyword, values) = Words(line);
            if (keyword == "host") { Done(); block = new(values, null, null, null, []); }
            else if (keyword == "match") Done();
            else if (block is null || values.Length == 0) continue;
            // ssh takes the first value it meets; only keys add up.
            else if (keyword == "hostname") block = block with { Address = block.Address ?? values[0] };
            else if (keyword == "user") block = block with { User = block.User ?? values[0] };
            else if (keyword == "port") block = block with { Port = block.Port ?? values[0] };
            else if (keyword == "identityfile") block = block with { KeyFiles = [.. block.KeyFiles, values[0]] };
        }
        Done();
        return blocks;
    }

    /// <summary>"Keyword value value", "Keyword=value" or with quotes; the keyword in small letters, empty for a comment.</summary>
    static (string Keyword, string[] Values) Words(string line)
    {
        var match = Regex.Match(line, @"^\s*([A-Za-z]+)(?:\s*=\s*|\s+)(.*?)\s*$");
        if (!match.Success) return ("", []);
        var values = new List<string>();
        foreach (Match word in Regex.Matches(match.Groups[2].Value, "\"([^\"]*)\"|[^\\s\"]+"))
        {
            if (word.Value.StartsWith('#')) break;
            values.Add(word.Groups[1].Success ? word.Groups[1].Value : word.Value);
        }
        return (match.Groups[1].Value.ToLowerInvariant(), [.. values]);
    }

    public static bool Has(string folder, string alias) =>
        Read(folder).Any(b => b.Names.Contains(alias, StringComparer.OrdinalIgnoreCase));

    /// <summary>Adds a server that is reached with the key file of that name in the same folder.</summary>
    public static void Add(string folder, SshServer server, string keyFile)
    {
        if (server.Problem() is { } problem) throw new IOException(problem);
        var path = Path.Combine(folder, "config");
        using var file = OperatingSystem.IsWindows()
            ? new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)
            : new FileStream(path, new FileStreamOptions
            {
                Mode = FileMode.OpenOrCreate, Access = FileAccess.ReadWrite, Share = FileShare.None,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
            });
        var old = new byte[file.Length];
        file.ReadExactly(old);
        if (old.Contains((byte)0)) throw new IOException("config 파일이 UTF-8이 아니어서 서버를 추가하지 못했습니다.");
        try { Write(file, Insert(old, server, keyFile)); }
        catch
        {
            Write(file, old);
            throw;
        }
    }

    static void Write(FileStream file, byte[] bytes)
    {
        file.Position = 0;
        file.Write(bytes);
        file.SetLength(bytes.Length);
        file.Flush(true);
    }

    /// <summary>
    /// The block goes before the first Host or Match: ssh takes the first value it finds, so a "Host *" above would win,
    /// and the options above all blocks would stop being for every server if they came after it.
    /// </summary>
    internal static byte[] Insert(byte[] old, SshServer server, string keyFile)
    {
        // One character per byte, so that any encoding comes back as it was.
        var text = Encoding.Latin1.GetString(old);
        var end = text.Contains("\r\n") ? "\r\n" : "\n";
        int mark = old.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? 3 : 0;

        int at = -1, comments = -1;
        for (int start = mark; start < text.Length;)
        {
            int next = text.IndexOf('\n', start) is var found and >= 0 ? found + 1 : text.Length;
            var line = text[start..next];
            if (Words(line).Keyword is "host" or "match") { at = comments >= 0 ? comments : start; break; }
            // A comment right above a block belongs to it.
            if (!line.TrimStart().StartsWith('#')) comments = -1;
            else if (comments < 0) comments = start;
            start = next;
        }

        string[] lines =
        [
            $"Host {server.Alias}", $"    HostName {server.Address}", .. server.Port is { } port ? [$"    Port {port}"] : Array.Empty<string>(),
            $"    User {server.User}", $"    IdentityFile ~/.ssh/{keyFile}", "    IdentitiesOnly yes"
        ];
        var block = string.Concat(lines.Select(l => l + end));
        if (at >= 0) block += end;
        else
        {
            at = text.Length;
            if (at > mark) block = (text.EndsWith('\n') ? "" : end) + end + block;
        }
        return [.. old.AsSpan(0, at), .. Encoding.UTF8.GetBytes(block), .. old.AsSpan(at)];
    }
}
