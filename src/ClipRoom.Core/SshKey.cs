using Org.BouncyCastle.Crypto.Parameters;
using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace ClipRoom.Core;

public enum SshKeyType { Ed25519, Rsa, MlDsa87P384 }

/// <summary>A new SSH key pair. <see cref="PrivateFile"/> is the private key file exactly as ssh-keygen writes it.</summary>
public sealed class SshKey
{
    public required SshKeyType Type { get; init; }
    /// <summary>One line, without a line break: what goes into authorized_keys.</summary>
    public required string PublicLine { get; init; }
    public required string Fingerprint { get; init; }
    public required byte[] PrivateFile { get; init; }
    public required bool Encrypted { get; init; }

    public string FileName => FileNameOf(Type);

    /// <summary>The name ssh-keygen gives a key of this type.</summary>
    public static string FileNameOf(SshKeyType type) => type switch
    {
        SshKeyType.Ed25519 => "id_ed25519",
        SshKeyType.Rsa => "id_rsa",
        SshKeyType.MlDsa87P384 => "id_mldsa87_p384",
        _ => throw new ArgumentOutOfRangeException(nameof(type))
    };
    public string Label => LabelOf(Type);

    public static string LabelOf(SshKeyType type) => type switch
    {
        SshKeyType.Ed25519 => "Ed25519",
        SshKeyType.Rsa => "RSA 4096",
        SshKeyType.MlDsa87P384 => "ML-DSA-87 + P-384",
        _ => throw new ArgumentOutOfRangeException(nameof(type))
    };

    public static string DescriptionOf(SshKeyType type) => type switch
    {
        SshKeyType.Ed25519 => "짧고 빠릅니다. 요즘 서버와 GitHub에서 모두 쓸 수 있습니다.",
        SshKeyType.Rsa => "Ed25519를 모르는 오래된 서버용입니다. 만드는 데 몇 초 걸립니다.",
        SshKeyType.MlDsa87P384 => "양자내성 서명과 ECDSA를 결합합니다. SSH 클라이언트와 서버 모두 ssh-mldsa87-p384를 지원해야 합니다.",
        _ => throw new ArgumentOutOfRangeException(nameof(type))
    };

    /// <summary>Overwrites the private key in memory.</summary>
    public void Forget() => CryptographicOperations.ZeroMemory(PrivateFile);

    /// <summary>
    /// Makes a key in the format of ssh-keygen: https://github.com/openssh/openssh-portable/blob/master/PROTOCOL.key.
    /// With a passphrase the private part is encrypted with aes256-ctr, its key from bcrypt_pbkdf.
    /// </summary>
    public static SshKey Generate(SshKeyType type, string comment, string passphrase)
    {
        comment = Regex.Replace(comment, @"[\s\p{Cc}]+", " ").Trim();
        var name = type switch
        {
            SshKeyType.Ed25519 => "ssh-ed25519",
            SshKeyType.Rsa => "ssh-rsa",
            SshKeyType.MlDsa87P384 => "ssh-mldsa87-p384",
            _ => throw new ArgumentOutOfRangeException(nameof(type))
        };
        byte[] publicBlob, privateFields;
        if (type == SshKeyType.Ed25519)
        {
            var seed = RandomNumberGenerator.GetBytes(32);
            var point = Ed25519.PublicKey(seed);
            publicBlob = Ssh(w => { w.String(name); w.String(point); });
            privateFields = Ssh(w => { w.String(name); w.String(point); w.String([.. seed, .. point]); });
            CryptographicOperations.ZeroMemory(seed);
        }
        else if (type == SshKeyType.MlDsa87P384)
        {
            // OpenSSH ssh-mldsa-ecdsa.c: each composite field starts with raw ML-DSA
            // bytes, followed by an SSH string (EC point) or mpint (EC scalar).
            using var ec = ECDsa.Create(ECCurve.NamedCurves.nistP384);
            var seed = RandomNumberGenerator.GetBytes(32);
            ECParameters p = default;
            byte[]? secret = null;
            try
            {
                p = ec.ExportParameters(true);
                var ml = MLDsaPrivateKeyParameters.FromSeed(MLDsaParameters.ml_dsa_87, seed);
                var combined = Ssh(w => { w.Raw(ml.GetPublicKeyEncoded()); w.String([4, .. p.Q.X!, .. p.Q.Y!]); });
                publicBlob = Ssh(w => { w.String(name); w.String(combined); });
                secret = Ssh(w => { w.Raw(seed); w.Mpint(p.D!); });
                privateFields = Ssh(w => { w.Raw(publicBlob); w.String(secret); });
            }
            finally
            {
                CryptographicOperations.ZeroMemory(seed);
                CryptographicOperations.ZeroMemory(p.D);
                CryptographicOperations.ZeroMemory(secret);
            }
        }
        else
        {
            using var rsa = RSA.Create(4096);
            var p = rsa.ExportParameters(true);
            publicBlob = Ssh(w => { w.String(name); w.Mpint(p.Exponent!); w.Mpint(p.Modulus!); });
            // OpenSSH's iqmp is q⁻¹ mod p, which is what .NET calls InverseQ.
            privateFields = Ssh(w =>
            {
                w.String(name);
                w.Mpint(p.Modulus!); w.Mpint(p.Exponent!); w.Mpint(p.D!);
                w.Mpint(p.InverseQ!); w.Mpint(p.P!); w.Mpint(p.Q!);
            });
            foreach (var secret in new[] { p.D, p.P, p.Q, p.DP, p.DQ, p.InverseQ }) CryptographicOperations.ZeroMemory(secret);
        }

        var encrypted = passphrase.Length > 0;
        var block = encrypted ? 16 : 8;
        var check = RandomNumberGenerator.GetBytes(4);
        var plain = Ssh(w =>
        {
            w.Raw(check); w.Raw(check);
            w.Raw(privateFields);
            w.String(comment);
        });
        var padded = new byte[plain.Length + (block - plain.Length % block) % block];
        plain.CopyTo(padded, 0);
        for (var i = plain.Length; i < padded.Length; i++) padded[i] = (byte)(i - plain.Length + 1);
        CryptographicOperations.ZeroMemory(plain);
        CryptographicOperations.ZeroMemory(privateFields);

        var kdfOptions = Array.Empty<byte>();
        var secretPart = padded;
        if (encrypted)
        {
            var salt = RandomNumberGenerator.GetBytes(16);
            kdfOptions = Ssh(w => { w.String(salt); w.Uint32(Rounds); });
            var password = Encoding.UTF8.GetBytes(passphrase);
            var derived = BcryptPbkdf.Derive(password, salt, Rounds, 48);
            secretPart = AesCtr(derived.AsSpan(0, 32), derived.AsSpan(32, 16), padded);
            CryptographicOperations.ZeroMemory(password);
            CryptographicOperations.ZeroMemory(derived);
            CryptographicOperations.ZeroMemory(padded);
        }

        var container = Ssh(w =>
        {
            w.Raw("openssh-key-v1\0"u8);
            w.String(encrypted ? "aes256-ctr" : "none");
            w.String(encrypted ? "bcrypt" : "none");
            w.String(kdfOptions);
            w.Uint32(1);
            w.String(publicBlob);
            w.String(secretPart);
        });
        CryptographicOperations.ZeroMemory(secretPart);
        var body = Convert.ToBase64String(container);
        CryptographicOperations.ZeroMemory(container);
        var file = new StringBuilder("-----BEGIN OPENSSH PRIVATE KEY-----\n");
        for (var at = 0; at < body.Length; at += 70) file.Append(body.AsSpan(at, Math.Min(70, body.Length - at))).Append('\n');
        file.Append("-----END OPENSSH PRIVATE KEY-----\n");

        return new SshKey
        {
            Type = type,
            PublicLine = $"{name} {Convert.ToBase64String(publicBlob)} {comment}".TrimEnd(),
            Fingerprint = "SHA256:" + Convert.ToBase64String(SHA256.HashData(publicBlob)).TrimEnd('='),
            PrivateFile = Encoding.ASCII.GetBytes(file.ToString()),
            Encrypted = encrypted,
        };
    }

    /// <summary>The default of ssh-keygen.</summary>
    const int Rounds = 24;

    /// <summary>The counter is the whole 16-byte block, counted up big-endian, as OpenSSH does.</summary>
    static byte[] AesCtr(ReadOnlySpan<byte> key, ReadOnlySpan<byte> iv, byte[] data)
    {
        using var aes = Aes.Create();
        aes.Key = key.ToArray();
        var counter = iv.ToArray();
        var stream = new byte[16];
        var result = new byte[data.Length];
        for (var at = 0; at < data.Length; at += 16)
        {
            aes.EncryptEcb(counter, stream, PaddingMode.None);
            for (var i = 0; i < 16 && at + i < data.Length; i++) result[at + i] = (byte)(data[at + i] ^ stream[i]);
            for (var i = 15; i >= 0 && ++counter[i] == 0; i--) { }
        }
        CryptographicOperations.ZeroMemory(stream);
        return result;
    }

    static byte[] Ssh(Action<SshWriter> write)
    {
        var writer = new SshWriter();
        write(writer);
        return writer.ToArray();
    }

    sealed class SshWriter
    {
        readonly MemoryStream stream = new();

        public void Raw(ReadOnlySpan<byte> bytes) => stream.Write(bytes);

        public void Uint32(int value)
        {
            Span<byte> bytes = stackalloc byte[4];
            BinaryPrimitives.WriteInt32BigEndian(bytes, value);
            stream.Write(bytes);
        }

        public void String(ReadOnlySpan<byte> value) { Uint32(value.Length); Raw(value); }
        public void String(string value) => String(Encoding.UTF8.GetBytes(value));

        /// <summary>From an unsigned big-endian number: no leading zeros, but one when the top bit is set.</summary>
        public void Mpint(byte[] unsigned)
        {
            var span = unsigned.AsSpan();
            while (span.Length > 0 && span[0] == 0) span = span[1..];
            if (span.Length > 0 && span[0] >= 0x80) { Uint32(span.Length + 1); stream.WriteByte(0); Raw(span); }
            else String(span);
        }

        public byte[] ToArray()
        {
            var bytes = stream.ToArray();
            // MemoryStream's buffer may hold secrets: clear it, not only the copy.
            CryptographicOperations.ZeroMemory(stream.GetBuffer());
            return bytes;
        }
    }
}

/// <summary>
/// Only what making an Ed25519 key needs: the public point of a seed (RFC 8032, 5.1.5). .NET has no Ed25519.
/// The scalar is used once, on the device that makes it, so plain BigInteger arithmetic is good enough here.
/// </summary>
static class Ed25519
{
    static readonly BigInteger P = BigInteger.Pow(2, 255) - 19;
    static readonly BigInteger D = Mod(-121665 * Inverse(121666));
    static readonly BigInteger Gx = BigInteger.Parse("15112221349535400772501151409588531511454012693041857206046113283949847762202");
    static readonly BigInteger Gy = BigInteger.Parse("46316835694926478169428394003475163141307993866256225615783033603165251855960");

    public static byte[] PublicKey(ReadOnlySpan<byte> seed)
    {
        var hash = SHA512.HashData(seed);
        hash[0] &= 248;
        hash[31] &= 127;
        hash[31] |= 64;
        var scalar = new BigInteger(hash.AsSpan(0, 32), isUnsigned: true);
        CryptographicOperations.ZeroMemory(hash);

        // Double and add, always computing the sum so that every bit takes the same steps.
        (BigInteger X, BigInteger Y, BigInteger Z, BigInteger T) q = (0, 1, 1, 0), g = (Gx, Gy, 1, Mod(Gx * Gy));
        for (var bit = 0; bit < 255; bit++)
        {
            var sum = Add(q, g);
            if (!(scalar >> bit).IsEven) q = sum;
            g = Add(g, g);
        }
        var z = Inverse(q.Z);
        var x = Mod(q.X * z);
        var y = Mod(q.Y * z);
        var point = new byte[32];
        y.TryWriteBytes(point, out _, isUnsigned: true);
        if (!x.IsEven) point[31] |= 0x80;
        return point;
    }

    /// <summary>Addition in extended coordinates, also right for doubling (RFC 8032, 5.1.4).</summary>
    static (BigInteger, BigInteger, BigInteger, BigInteger) Add((BigInteger X, BigInteger Y, BigInteger Z, BigInteger T) p, (BigInteger X, BigInteger Y, BigInteger Z, BigInteger T) q)
    {
        var a = Mod((p.Y - p.X) * (q.Y - q.X));
        var b = Mod((p.Y + p.X) * (q.Y + q.X));
        var c = Mod(2 * p.T * q.T * D);
        var d = Mod(2 * p.Z * q.Z);
        var (e, f, g, h) = (b - a, d - c, d + c, b + a);
        return (Mod(e * f), Mod(g * h), Mod(f * g), Mod(e * h));
    }

    static BigInteger Mod(BigInteger value) => (value % P + P) % P;
    static BigInteger Inverse(BigInteger value) => BigInteger.ModPow(value, P - 2, P);
}

/// <summary>OpenBSD's bcrypt_pbkdf, which OpenSSH uses to turn a passphrase into the key of a private key file.</summary>
static class BcryptPbkdf
{
    public static byte[] Derive(byte[] password, byte[] salt, int rounds, int length)
    {
        const int size = 32;
        var stride = (length + size - 1) / size;
        var amount = (length + stride - 1) / stride;
        var key = new byte[length];
        var hashedPassword = SHA512.HashData(password);
        var output = new byte[size];
        var left = length;
        for (var count = 1; left > 0; count++)
        {
            var countedSalt = new byte[salt.Length + 4];
            salt.CopyTo(countedSalt, 0);
            BinaryPrimitives.WriteInt32BigEndian(countedSalt.AsSpan(salt.Length), count);
            var round = Hash(hashedPassword, SHA512.HashData(countedSalt));
            round.CopyTo(output, 0);
            for (var i = 1; i < rounds; i++)
            {
                round = Hash(hashedPassword, SHA512.HashData(round));
                for (var j = 0; j < size; j++) output[j] ^= round[j];
            }
            // Not like PBKDF2: the bytes of each count are spread over the key.
            amount = Math.Min(amount, left);
            int k;
            for (k = 0; k < amount; k++)
            {
                var to = k * stride + (count - 1);
                if (to >= length) break;
                key[to] = output[k];
            }
            left -= k;
        }
        CryptographicOperations.ZeroMemory(hashedPassword);
        CryptographicOperations.ZeroMemory(output);
        return key;
    }

    static byte[] Hash(byte[] hashedPassword, byte[] hashedSalt)
    {
        var blowfish = new Blowfish();
        blowfish.ExpandState(hashedSalt, hashedPassword);
        for (var i = 0; i < 64; i++)
        {
            blowfish.ExpandState(null, hashedSalt);
            blowfish.ExpandState(null, hashedPassword);
        }
        var magic = "OxychromaticBlowfishSwatDynamite"u8;
        var data = new uint[8];
        for (var i = 0; i < 8; i++) data[i] = BinaryPrimitives.ReadUInt32BigEndian(magic[(i * 4)..]);
        for (var i = 0; i < 64; i++)
            for (var j = 0; j < 8; j += 2) blowfish.Encipher(ref data[j], ref data[j + 1]);
        var result = new byte[32];
        for (var i = 0; i < 8; i++) BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(i * 4), data[i]);
        blowfish.Clear();
        return result;
    }

    sealed class Blowfish
    {
        readonly uint[] p = new uint[18], s = new uint[1024];

        public Blowfish()
        {
            Pi.Words.AsSpan(0, 18).CopyTo(p);
            Pi.Words.AsSpan(18).CopyTo(s);
        }

        /// <summary>Blowfish_expandstate, or Blowfish_expand0state without <paramref name="data"/>.</summary>
        public void ExpandState(byte[]? data, byte[] key)
        {
            var at = 0;
            for (var i = 0; i < 18; i++) p[i] ^= Word(key, ref at);
            at = 0;
            uint left = 0, right = 0;
            for (var i = 0; i < 18 + 1024; i += 2)
            {
                if (data is not null)
                {
                    left ^= Word(data, ref at);
                    right ^= Word(data, ref at);
                }
                Encipher(ref left, ref right);
                var to = i < 18 ? p.AsSpan(i) : s.AsSpan(i - 18);
                to[0] = left;
                to[1] = right;
            }
        }

        /// <summary>Four bytes, big-endian, starting over at the end.</summary>
        static uint Word(byte[] bytes, ref int at)
        {
            uint word = 0;
            for (var i = 0; i < 4; i++)
            {
                if (at >= bytes.Length) at = 0;
                word = word << 8 | bytes[at++];
            }
            return word;
        }

        uint F(uint x) => ((s[x >> 24] + s[0x100 + (x >> 16 & 0xff)]) ^ s[0x200 + (x >> 8 & 0xff)]) + s[0x300 + (x & 0xff)];

        public void Encipher(ref uint left, ref uint right)
        {
            var l = left ^ p[0];
            var r = right;
            for (var n = 1; n <= 16; n += 2)
            {
                r ^= F(l) ^ p[n];
                l ^= F(r) ^ p[n + 1];
            }
            left = r ^ p[17];
            right = l;
        }

        public void Clear()
        {
            Array.Clear(p);
            Array.Clear(s);
        }
    }

    /// <summary>
    /// Blowfish starts from the hexadecimal digits of π after the point: 18 words for P, then the four S-boxes.
    /// Computed once (Machin's formula) instead of a table of 1042 constants.
    /// </summary>
    internal static class Pi
    {
        public static readonly uint[] Words = Compute();

        static uint[] Compute()
        {
            const int count = 18 + 1024, guard = 64;
            const int bits = count * 32 + guard;
            var one = BigInteger.One << bits;
            var pi = 16 * ArcTanInverse(5, one) - 4 * ArcTanInverse(239, one);
            var fraction = (pi - 3 * one) >> guard;
            var words = new uint[count];
            for (var i = 0; i < count; i++) words[i] = (uint)(fraction >> (count - 1 - i) * 32 & uint.MaxValue);
            return words;
        }

        /// <summary>atan(1/x), times <paramref name="one"/>.</summary>
        static BigInteger ArcTanInverse(int x, BigInteger one)
        {
            var power = one / x;
            var sum = power;
            var square = x * x;
            for (var n = 3; !power.IsZero; n += 2)
            {
                power /= square;
                sum += (n / 2 % 2 == 1 ? -power : power) / n;
            }
            return sum;
        }
    }
}
