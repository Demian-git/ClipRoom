using System.Security.Cryptography;
using System.Text;

namespace ClipRoom.Core;

public sealed record Update(Version Version, string File, string Sha256);

/// <summary>
/// New versions from the project's public GitHub releases; no account is needed. Each release carries
/// update.txt (version and SHA-256 of every file) with a signature. Only what is signed with the key
/// kept outside GitHub is accepted, so a stolen GitHub account is not enough to reach the devices.
/// </summary>
public sealed class Updater
{
    public const string Repository = "Demian-git/ClipRoom";
    public const string ReleasePage = "https://github.com/" + Repository + "/releases/latest";
    const string PublicKey = "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEqIAVRcnOD6T/yCJz0SUMj1yjByLyv2muwfjeM1PgTU8o/f9qis6xwpQHRiqmfqWaZVu+DYQVDnnqYqCF5F+P7w==";
    const int MaxFile = 200 * 1024 * 1024;

    readonly HttpClient http = new() { Timeout = TimeSpan.FromMinutes(10) };
    readonly string from, file;
    readonly byte[] key;

    public static Version Current
    {
        get { var v = typeof(Updater).Assembly.GetName().Version!; return new Version(v.Major, v.Minor, v.Build); }
    }

    /// <param name="file">The file of this platform in a release: ClipRoom.exe or ClipRoom.apk.</param>
    public Updater(string file) : this(file, $"https://github.com/{Repository}/releases/", Convert.FromBase64String(PublicKey)) { }

    /// <summary>For a browser, where the app does not install the file itself.</summary>
    public static string Page(Update update) => $"https://github.com/{Repository}/releases/download/v{update.Version}/{update.File}";

    internal Updater(string file, string from, byte[] key)
    {
        (this.file, this.from, this.key) = (file, from, key);
        http.DefaultRequestHeaders.UserAgent.ParseAdd("ClipRoom");
    }

    /// <summary>The newer version, or null when this is the newest. Throws when that cannot be found out.</summary>
    public async Task<Update?> CheckAsync(CancellationToken ct = default)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(20));
        var list = await Small("update.txt", limit.Token);
        var signature = await Small("update.txt.sig", limit.Token);
        if (!Primitives.Verify(key, list, signature))
            throw new InvalidDataException("업데이트의 서명이 올바르지 않습니다.");

        // First line: version. Then "<sha256>  <file>", as sha256sum writes it.
        var lines = Encoding.UTF8.GetString(list).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var version = Version.Parse(lines[0]);
        if (version <= Current) return null;
        var hash = lines.Skip(1).Select(l => l.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .FirstOrDefault(p => p.Length == 2 && p[1] == file)?[0];
        return hash is null ? null : new Update(version, file, hash);
    }

    async Task<byte[]> Small(string name, CancellationToken ct)
    {
        using var answer = await http.GetAsync(from + "latest/download/" + name, HttpCompletionOption.ResponseHeadersRead, ct);
        answer.EnsureSuccessStatusCode();
        var buffer = new byte[16 * 1024];
        await using var stream = await answer.Content.ReadAsStreamAsync(ct);
        var size = await stream.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, ct);
        return buffer[..size];
    }

    /// <summary>Saves the file at <paramref name="path"/>, only if it is exactly the signed one.</summary>
    public async Task DownloadAsync(Update update, string path, Action<int>? percent = null, CancellationToken ct = default)
    {
        var part = path + ".part";
        try
        {
            using (var answer = await http.GetAsync($"{from}download/v{update.Version}/{update.File}", HttpCompletionOption.ResponseHeadersRead, ct))
            {
                answer.EnsureSuccessStatusCode();
                var total = answer.Content.Headers.ContentLength ?? 0;
                using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                await using var stream = await answer.Content.ReadAsStreamAsync(ct);
                await using (var output = File.Create(part))
                {
                    var buffer = new byte[81920];
                    long done = 0;
                    var shown = -1;
                    while (await stream.ReadAsync(buffer, ct) is var n and > 0)
                    {
                        if ((done += n) > MaxFile) throw new InvalidDataException("업데이트 파일이 너무 큽니다.");
                        sha.AppendData(buffer, 0, n);
                        await output.WriteAsync(buffer.AsMemory(0, n), ct);
                        var now = total > 0 ? (int)(done * 100 / total) : 0;
                        if (now != shown) percent?.Invoke(shown = now);
                    }
                }
                if (!Convert.ToHexString(sha.GetHashAndReset()).Equals(update.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("받은 파일이 서명된 것과 다릅니다.");
            }
            File.Move(part, path, overwrite: true);
        }
        finally { File.Delete(part); }
    }
}
