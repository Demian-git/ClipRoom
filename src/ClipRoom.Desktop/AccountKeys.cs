using System.Buffers.Binary;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using ClipRoom.Core;

namespace ClipRoom.Desktop;

/// <summary>A key in the .ssh folder. Without a .pub file beside it only its name is known.</summary>
internal sealed record AccountKey(string Name, string? PublicLine, string? Type, string? Comment, string? Fingerprint, bool HasPrivate,
    IReadOnlyList<SshConfig.Block> Servers);

internal static class AccountKeys
{
    public static string Folder
    {
        get
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!Path.IsPathFullyQualified(home)) throw new IOException("사용자 계정 폴더를 찾지 못했습니다.");
            return Path.Combine(home, ".ssh");
        }
    }

    /// <summary>
    /// The keys in the folder, by name. Private key files are never opened, only looked for:
    /// all that is shown comes from the .pub files and the config.
    /// </summary>
    public static IReadOnlyList<AccountKey> List(string folder)
    {
        if (!Directory.Exists(folder)) return [];
        IReadOnlyList<SshConfig.Block> blocks;
        try { blocks = SshConfig.Read(folder); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { blocks = []; }

        var ignoreCase = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var servers = new Dictionary<string, List<SshConfig.Block>>(ignoreCase);
        foreach (var block in blocks)
        {
            var names = block.Names.Where(n => n.IndexOfAny(['*', '?', '!']) < 0).ToArray();
            if (names.Length == 0) continue;
            foreach (var name in block.KeyFiles.Select(f => NameIn(folder, f)).OfType<string>().Distinct(ignoreCase))
            {
                if (!servers.TryGetValue(name, out var list)) servers[name] = list = [];
                list.Add(block with { Names = names });
            }
        }

        var keys = new List<AccountKey>();
        foreach (var path in Directory.EnumerateFiles(folder, "*.pub"))
        {
            var name = Path.GetFileNameWithoutExtension(path);
            if (ReadPublic(path) is { } key)
                keys.Add(new(name, key.Line, key.Type, key.Comment, key.Fingerprint, File.Exists(Path.Combine(folder, name)), servers.GetValueOrDefault(name) ?? []));
        }
        // A private key without its .pub: known by its usual name or from the config.
        foreach (var name in Directory.EnumerateFiles(folder, "id_*").Select(f => Path.GetFileName(f)).Where(n => !n.Contains('.')).Concat(servers.Keys).Distinct(ignoreCase))
            if (!keys.Any(k => ignoreCase.Equals(k.Name, name)) && File.Exists(Path.Combine(folder, name)))
                keys.Add(new(name, null, null, null, null, true, servers.GetValueOrDefault(name) ?? []));
        return [.. keys.OrderBy(k => k.Name, StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>The name of a file that the config gives as IdentityFile, or null if it is not in this folder.</summary>
    static string? NameIn(string folder, string file)
    {
        var home = Path.GetDirectoryName(Path.GetFullPath(folder))!;
        foreach (var start in new[] { "~", "%d", "${HOME}", "${USERPROFILE}" })
            if (file.StartsWith(start + "/", StringComparison.OrdinalIgnoreCase) || file.StartsWith(start + "\\", StringComparison.OrdinalIgnoreCase))
            {
                file = home + Path.DirectorySeparatorChar + file[(start.Length + 1)..];
                break;
            }
        if (!Path.IsPathFullyQualified(file)) return null;
        file = Path.GetFullPath(file);
        var same = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!string.Equals(Path.GetDirectoryName(file), Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)), same)) return null;
        var name = Path.GetFileName(file);
        return name.EndsWith(".pub", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;
    }

    /// <summary>Null for anything but one public key: a certificate, or a private key under a wrong name, is not shown.</summary>
    static (string Line, string Type, string Comment, string Fingerprint)? ReadPublic(string path)
    {
        try
        {
            if (new FileInfo(path).Length > 64 * 1024) return null;
            var line = File.ReadAllText(path).Trim();
            var match = Regex.Match(line, @"\A((?:ssh|ecdsa|sk-ssh|sk-ecdsa)-[A-Za-z0-9@.-]+)[ \t]+([A-Za-z0-9+/]+={0,2})(?:[ \t]+([^\r\n]*))?\z");
            if (!match.Success) return null;
            var type = match.Groups[1].Value;
            var blob = Convert.FromBase64String(match.Groups[2].Value);
            // The key itself starts with its type.
            if (blob.Length < 4 || BinaryPrimitives.ReadUInt32BigEndian(blob) != type.Length || !blob.AsSpan(4).StartsWith(Encoding.ASCII.GetBytes(type))) return null;
            if (type.Contains("-cert-")) return null;
            var label = type switch
            {
                "ssh-ed25519" => "Ed25519",
                "ssh-rsa" => "RSA",
                "ssh-mldsa87-p384" => "ML-DSA-87 + P-384",
                _ when type.StartsWith("ecdsa-sha2-nistp") => "ECDSA P-" + type[^3..],
                _ when type.StartsWith("sk-") => "보안 키",
                _ => type
            };
            return (line, label, match.Groups[3].Value, "SHA256:" + Convert.ToBase64String(SHA256.HashData(blob)).TrimEnd('='));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatException) { return null; }
    }

    /// <summary>What is wrong with a name for a key file and server, or null.</summary>
    public static string? NameProblem(string name) =>
        !Regex.IsMatch(name, @"\A[A-Za-z0-9_][A-Za-z0-9_.-]{0,63}\z") || name.EndsWith('.')
            ? "이름은 영문, 숫자, -, _, . 으로 64자까지 쓸 수 있습니다."
        : name.EndsWith(".pub", StringComparison.OrdinalIgnoreCase)
            || Regex.IsMatch(name, @"\A(config|known_hosts.*|authorized_keys.*|environment|rc|(con|prn|aux|nul|com\d|lpt\d)(\..*)?)\z", RegexOptions.IgnoreCase)
            ? "이 이름은 다른 용도로 쓰입니다. 다른 이름을 입력하세요."
        : null;

    /// <summary>
    /// Saves a key under a name of its own, and adds the server it is for to the config. A name that is taken
    /// is refused, and a key whose server could not be added does not stay.
    /// </summary>
    public static string SaveAs(string folder, SshKey key, string name, SshServer? server)
    {
        CheckFree(folder, name, server);
        CreateFolder(folder);
        var path = Path.Combine(folder, name);
        Write(path, key);
        if (server is null) return path;
        try { SshConfig.Add(folder, server, name); }
        catch
        {
            File.Delete(path);
            File.Delete(path + ".pub");
            throw;
        }
        return path;
    }

    /// <summary>Throws with the reason if a key of this name cannot be saved. Making a key takes time, so this is asked first.</summary>
    public static void CheckFree(string folder, string name, SshServer? server)
    {
        if ((NameProblem(name) ?? server?.Problem()) is { } problem) throw new IOException(problem);
        var path = Path.Combine(folder, name);
        if (File.Exists(path) || File.Exists(path + ".pub") || Directory.Exists(path)) throw new IOException($"{name} 파일이 이미 있습니다. 다른 이름을 입력하세요.");
        if (server is not null && SshConfig.Has(folder, server.Alias)) throw new IOException($"config에 {server.Alias} 서버가 이미 있습니다. 다른 이름을 입력하세요.");
    }

    static void CreateFolder(string folder)
    {
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(folder);
        else Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    /// <summary>Saves a key under the usual name of its type, with a number if that is taken.</summary>
    public static string Save(string folder, SshKey key)
    {
        CreateFolder(folder);
        for (int i = 1; ; i++)
        {
            var path = Path.Combine(folder, i == 1 ? key.FileName : $"{key.FileName}_{i}");
            if (File.Exists(path) || File.Exists(path + ".pub")) continue;
            Write(path, key);
            return path;
        }
    }

    static void Write(string path, SshKey key)
    {
        // Both files use CreateNew, even if another process creates a key after the check.
        var pub = path + ".pub";
        var privateFile = CreatePrivate(path);
        bool createdPublic = false;
        try
        {
            using (privateFile)
            using (var publicFile = new FileStream(pub, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                createdPublic = true;
                privateFile.Write(key.PrivateFile);
                publicFile.Write(Encoding.UTF8.GetBytes(key.PublicLine + "\n"));
            }
        }
        catch
        {
            File.Delete(path);
            if (createdPublic) File.Delete(pub);
            throw;
        }
    }

    static FileStream CreatePrivate(string path)
    {
        if (!OperatingSystem.IsWindows())
            return new FileStream(path, new FileStreamOptions
            {
                Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
            });

        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User ?? throw new IOException("Windows 계정을 확인할 수 없습니다.");
        var security = new FileSecurity();
        security.SetOwner(user);
        security.SetAccessRuleProtection(true, false);
        security.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl, AccessControlType.Allow));
        return new FileInfo(path).Create(FileMode.CreateNew, FileSystemRights.Write | FileSystemRights.Synchronize, FileShare.None,
            4096, FileOptions.None, security);
    }
}
