using System.Security.Cryptography;

namespace ClipRoom.Core;

/// <summary>The system's own cryptography that ClipRoom needs, in one place.</summary>
static class Primitives
{
    public const int PointSize = 65;

    public static byte[] Stretch(byte[] code, byte[] salt, int iterations) =>
        Rfc2898DeriveBytes.Pbkdf2(code, salt, iterations, HashAlgorithmName.SHA256, 32);

    /// <summary>ECDSA on P-256 with SHA-256, signature as openssl writes it.</summary>
    public static bool Verify(byte[] publicKey, byte[] data, byte[] signature)
    {
        using var ecdsa = ECDsa.Create();
        ecdsa.ImportSubjectPublicKeyInfo(publicKey, out _);
        return ecdsa.VerifyData(data, signature, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
    }
}

/// <summary>A P-256 key used for one connection and then forgotten.</summary>
sealed class EphemeralKey : IDisposable
{
    readonly ECDiffieHellman key = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);

    /// <summary>Uncompressed form: 4, X, Y.</summary>
    public void WritePublic(Span<byte> to)
    {
        var q = key.ExportParameters(false).Q;
        to[0] = 4;
        q.X.CopyTo(to[1..]);
        q.Y.CopyTo(to[33..]);
    }

    /// <summary>SHA-256 of the shared X coordinate.</summary>
    public byte[] Agree(ReadOnlySpan<byte> point)
    {
        if (point.Length != Primitives.PointSize || point[0] != 4) throw new InvalidDataException("Bad public key.");
        using var theirs = ECDiffieHellman.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint { X = point[1..33].ToArray(), Y = point[33..65].ToArray() },
        });
        return key.DeriveKeyFromHash(theirs.PublicKey, HashAlgorithmName.SHA256);
    }

    public void Dispose() => key.Dispose();
}
