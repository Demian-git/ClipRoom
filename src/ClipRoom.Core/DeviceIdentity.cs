using System.Security.Cryptography;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;

namespace ClipRoom.Core;

/// <summary>Room identities are independent of exported SSH keys. Both signatures are mandatory.</summary>
static class DeviceIdentity
{
    const int SeedSize = 32, MlPublicSize = 2592, MlSignatureSize = 4627, EcSignatureSize = 96;
    const int PointSize = 97;
    public const int LegacyPublicSize = 91; // DER SubjectPublicKeyInfo for P-256
    const int PublicSize = MlPublicSize + PointSize;
    static readonly MLDsaParameters Ml = MLDsaParameters.ml_dsa_87;

    public static (byte[] Secret, byte[] Public) Create()
    {
        using var ec = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        var point = ec.ExportParameters(false).Q;
        var seed = RandomNumberGenerator.GetBytes(SeedSize);
        var pkcs8 = ec.ExportPkcs8PrivateKey();
        try
        {
            var ml = MLDsaPrivateKeyParameters.FromSeed(Ml, seed);
            return ([.. seed, .. pkcs8], [.. ml.GetPublicKeyEncoded(), 4, .. point.X!, .. point.Y!]);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(seed);
            CryptographicOperations.ZeroMemory(pkcs8);
        }
    }

    // Pin the complete pair in membership lists without exceeding the 64 KiB Move frame.
    public static byte[] Pin(byte[] key) => SHA384.HashData(key);

    public static byte[] Sign(byte[] secret, byte[] key, byte[] message)
    {
        using var ec = ECDsa.Create();
        ec.ImportPkcs8PrivateKey(secret.AsSpan(SeedSize), out _);
        byte[] input = [.. message, .. Pin(key)];
        var signer = new MLDsaSigner(Ml, false);
        var seed = secret[..SeedSize];
        try { signer.Init(true, MLDsaPrivateKeyParameters.FromSeed(Ml, seed)); }
        finally { CryptographicOperations.ZeroMemory(seed); }
        signer.BlockUpdate(input);
        return [.. signer.GenerateSignature(), .. ec.SignData(input, HashAlgorithmName.SHA384, DSASignatureFormat.IeeeP1363FixedFieldConcatenation)];
    }

    public static bool Verify(byte[] key, byte[] message, byte[] signature)
    {
        if (key.Length != PublicSize || key[MlPublicSize] != 4 || signature.Length != MlSignatureSize + EcSignatureSize) return false;
        using var ec = ECDsa.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP384,
            Q = new ECPoint { X = key[^96..^48], Y = key[^48..] }
        });
        byte[] input = [.. message, .. Pin(key)];
        if (!ec.VerifyData(input, signature.AsSpan(MlSignatureSize), HashAlgorithmName.SHA384, DSASignatureFormat.IeeeP1363FixedFieldConcatenation)) return false;
        var verifier = new MLDsaSigner(Ml, false);
        verifier.Init(false, MLDsaPublicKeyParameters.FromEncoding(Ml, key[..MlPublicSize]));
        verifier.BlockUpdate(input);
        return verifier.VerifySignature(signature[..MlSignatureSize]);
    }

    // Only v2 pins use this transition proof. No v2 key can sign a v3 session by itself.
    static byte[] Transition(Guid id, byte[] pin) => [.. "cliproom/3 upgrade"u8, .. id.ToByteArray(bigEndian: true), .. pin];

    public static byte[] Upgrade(byte[] oldSecret, Guid id, byte[] key)
    {
        using var ec = ECDsa.Create();
        ec.ImportPkcs8PrivateKey(oldSecret, out _);
        return ec.SignData(Transition(id, Pin(key)), HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
    }

    public static bool Matches(byte[] known, HelloMessage hello)
    {
        var pin = Pin(hello.PublicKey);
        if (known.Length == pin.Length) return known.AsSpan().SequenceEqual(pin);
        return known.Length == LegacyPublicSize && hello.Upgrade is { Length: <= 72 } proof &&
            Primitives.Verify(known, Transition(hello.Device, pin), proof);
    }
}
