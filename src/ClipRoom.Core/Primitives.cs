using System.Security.Cryptography;
using Org.BouncyCastle.Crypto.Kems;
using Org.BouncyCastle.Crypto.Parameters;

namespace ClipRoom.Core;

/// <summary>The system's own cryptography that ClipRoom needs, in one place.</summary>
static class Primitives
{
    public const int PointSize = 97;

    public static byte[] Stretch(byte[] code, byte[] salt, int iterations) =>
        Rfc2898DeriveBytes.Pbkdf2(code, salt, iterations, HashAlgorithmName.SHA384, 32);

    /// <summary>ECDSA on P-256 with SHA-256, signature as openssl writes it.</summary>
    public static bool Verify(byte[] publicKey, byte[] data, byte[] signature)
    {
        using var ecdsa = ECDsa.Create();
        ecdsa.ImportSubjectPublicKeyInfo(publicKey, out _);
        return ecdsa.VerifyData(data, signature, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
    }

    public static (byte[] Secret, byte[] Public) NewIdentity() => DeviceIdentity.Create();
}

/// <summary>A P-384 key and ML-KEM-1024 used for one connection and then forgotten.</summary>
sealed class EphemeralKey : IDisposable
{
    public const int KemSize = 1568; // Both the encapsulation key and the ciphertext.
    static readonly MLKemParameters Kem = MLKemParameters.ml_kem_1024;
    readonly ECDiffieHellman key = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP384);
    MLKemPrivateKeyParameters? offer;

    public void Offer(Span<byte> output)
    {
        var seed = RandomNumberGenerator.GetBytes(64);
        try { offer = MLKemPrivateKeyParameters.FromSeed(Kem, seed); }
        finally { CryptographicOperations.ZeroMemory(seed); }
        offer.GetPublicKeyEncoded().CopyTo(output);
    }

    public static void Answer(ReadOnlySpan<byte> input, Span<byte> output, Span<byte> secret)
    {
        var kem = new MLKemEncapsulator(Kem);
        kem.Init(MLKemPublicKeyParameters.FromEncoding(Kem, input.ToArray()));
        kem.Encapsulate(output, secret);
    }

    public void Finish(ReadOnlySpan<byte> input, Span<byte> secret)
    {
        var kem = new MLKemDecapsulator(Kem);
        kem.Init(offer ?? throw new InvalidOperationException());
        kem.Decapsulate(input, secret);
        offer = null;
    }

    /// <summary>Uncompressed form: 4, X, Y.</summary>
    public void WritePublic(Span<byte> to)
    {
        var q = key.ExportParameters(false).Q;
        to[0] = 4;
        q.X.CopyTo(to[1..]);
        q.Y.CopyTo(to[49..]);
    }

    /// <summary>The raw fixed-width ECDH shared secret.</summary>
    public byte[] Agree(ReadOnlySpan<byte> point)
    {
        if (point.Length != Primitives.PointSize || point[0] != 4) throw new InvalidDataException("Bad public key.");
        using var theirs = ECDiffieHellman.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP384,
            Q = new ECPoint { X = point[1..49].ToArray(), Y = point[49..97].ToArray() },
        });
        return key.DeriveRawSecretAgreement(theirs.PublicKey);
    }

    public void Dispose() => key.Dispose();
}
