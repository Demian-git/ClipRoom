using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace ClipRoom.Core;

/// <summary>A public key as it stands in a .pub file. <see cref="Line"/> is what goes into authorized_keys.</summary>
public sealed record SshPublicKey(string Line, string Type, string Comment, string Fingerprint)
{
    /// <summary>More than any key file needs.</summary>
    public const int MaxFile = 64 * 1024;

    /// <summary>Null for anything but one public key: not a certificate, and above all not a private key under a wrong name.</summary>
    public static SshPublicKey? Parse(string text)
    {
        var line = text.Trim('\uFEFF', ' ', '\t', '\r', '\n');
        var match = Regex.Match(line, @"\A((?:ssh|ecdsa|sk-ssh|sk-ecdsa)-[A-Za-z0-9@.-]+)[ \t]+([A-Za-z0-9+/]+={0,2})(?:[ \t]+([^\r\n]*))?\z");
        if (!match.Success) return null;
        byte[] blob;
        try { blob = Convert.FromBase64String(match.Groups[2].Value); }
        catch (FormatException) { return null; }
        var type = match.Groups[1].Value;
        // The key itself starts with its type.
        if (TypeOf(blob) != type || type.Contains("-cert-")) return null;
        return new(line, LabelOf(type), match.Groups[3].Value, "SHA256:" + Convert.ToBase64String(SHA256.HashData(blob)).TrimEnd('='));
    }

    /// <summary>
    /// The public key that an OpenSSH private key file carries in the clear, in front of the private part:
    /// neither that part nor its passphrase is needed. Null for any other file.
    /// </summary>
    public static SshPublicKey? FromPrivateFile(string text)
    {
        var match = Regex.Match(text, @"\A\s*-----BEGIN OPENSSH PRIVATE KEY-----([A-Za-z0-9+/=\s]+)-----END OPENSSH PRIVATE KEY-----\s*\z");
        if (!match.Success) return null;
        byte[]? file = null;
        try
        {
            file = Convert.FromBase64String(match.Groups[1].Value);
            ReadOnlySpan<byte> rest = file;
            var magic = "openssh-key-v1\0"u8;
            if (!rest.StartsWith(magic)) return null;
            rest = rest[magic.Length..];
            // Cipher, kdf and its options.
            for (var i = 0; i < 3; i++) if (!Next(ref rest, out _)) return null;
            if (rest.Length < 4 || BinaryPrimitives.ReadUInt32BigEndian(rest) != 1) return null;
            rest = rest[4..];
            return Next(ref rest, out var blob) && TypeOf(blob) is { } type ? Parse($"{type} {Convert.ToBase64String(blob)}") : null;
        }
        catch (FormatException) { return null; }
        finally { if (file is not null) CryptographicOperations.ZeroMemory(file); }
    }

    static bool Next(ref ReadOnlySpan<byte> from, out ReadOnlySpan<byte> value)
    {
        value = default;
        if (from.Length < 4) return false;
        var length = BinaryPrimitives.ReadUInt32BigEndian(from);
        if (length > from.Length - 4) return false;
        value = from.Slice(4, (int)length);
        from = from[(4 + (int)length)..];
        return true;
    }

    static string? TypeOf(ReadOnlySpan<byte> blob) => Next(ref blob, out var type) ? Encoding.ASCII.GetString(type) : null;

    static string LabelOf(string type) => type switch
    {
        "ssh-ed25519" => "Ed25519",
        "ssh-rsa" => "RSA",
        "ssh-mldsa87-p384" => "ML-DSA-87 + P-384",
        _ when type.StartsWith("ecdsa-sha2-nistp") => "ECDSA P-" + type[^3..],
        _ when type.StartsWith("sk-") => "보안 키",
        _ => type
    };
}
