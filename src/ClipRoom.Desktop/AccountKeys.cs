using System.Buffers.Binary;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using ClipRoom.Core;

namespace ClipRoom.Desktop;

/// <summary>A key in the list, as its .pub file has it now. Without a readable one only the place is known.</summary>
internal sealed record AccountKey(string Path, string? PublicLine, string? Type, string? Comment, string? Fingerprint)
{
    public string Name => System.IO.Path.GetFileName(Path);
}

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
    /// The key that a file belongs to, whether the private key or its .pub was chosen.
    /// The private key file is never opened: all that is shown comes from the .pub beside it.
    /// </summary>
    public static AccountKey Read(string path)
    {
        if (path.EndsWith(".pub", StringComparison.OrdinalIgnoreCase)) path = path[..^4];
        return ReadPublic(path + ".pub") is { } key ? new(path, key.Line, key.Type, key.Comment, key.Fingerprint) : new(path, null, null, null, null);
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

    public static string Save(string folder, SshKey key)
    {
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(folder);
        else Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        for (int i = 1; ; i++)
        {
            var path = Path.Combine(folder, i == 1 ? key.FileName : $"{key.FileName}_{i}");
            var pub = path + ".pub";
            if (File.Exists(path) || File.Exists(pub)) continue;

            // Both files use CreateNew, even if another process creates a key after the check.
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
                return path;
            }
            catch
            {
                File.Delete(path);
                if (createdPublic) File.Delete(pub);
                throw;
            }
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
