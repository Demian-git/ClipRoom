using System.Buffers.Binary;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace ClipRoom.Core;

public sealed class WrongKeyException() : Exception("The other device uses a different key.");

/// <summary>What a connection runs over: a socket, or another connection that carries it.</summary>
sealed record Wire(Stream Stream, Action Close)
{
    public static Wire Of(Socket socket)
    {
        socket.NoDelay = true;
        return new(new NetworkStream(socket, ownsSocket: false), () =>
        {
            try { socket.Shutdown(SocketShutdown.Both); } catch { /* already gone */ }
            socket.Dispose();
        });
    }
}

/// <summary>
/// One encrypted connection. Fresh P-384 and ML-KEM-1024 keys are agreed per connection and mixed with a key both
/// sides already have: the room key between members, or the stretched invite code for a newcomer.
/// So recorded traffic stays closed even if that key leaks later. See docs/PROTOCOL.md.
/// </summary>
sealed class SecureChannel : IDisposable
{
    public const int MaxPlain = 64 * 1024;
    const int TagSize = 16;
    const int ProofSize = 48;
    const int KemOffset = 5 + Primitives.PointSize;
    internal const int PrologueSize = KemOffset + EphemeralKey.KemSize + ProofSize;
    static readonly byte[] Magic = "CLR3"u8.ToArray();
    const byte MemberMode = 1, InviteMode = 2;

    readonly Wire wire;
    readonly Stream stream;
    readonly AesGcm sendKey, receiveKey;
    readonly SemaphoreSlim sendLock = new(1, 1);
    readonly byte[] sendFrame = new byte[4 + MaxPlain + TagSize];
    readonly byte[] receiveFrame = new byte[MaxPlain + TagSize];
    readonly byte[] plain = new byte[MaxPlain];
    ulong sent, received;

    /// <summary>Hash of both opening messages: different for every connection, the same at both ends.</summary>
    public byte[] Transcript { get; }

    SecureChannel(Wire wire, ReadOnlySpan<byte> sendKey, ReadOnlySpan<byte> receiveKey, byte[] transcript)
    {
        Transcript = transcript;
        this.wire = wire;
        stream = wire.Stream;
        this.sendKey = new AesGcm(sendKey, TagSize);
        this.receiveKey = new AesGcm(receiveKey, TagSize);
    }

    /// <summary>Between members. Whoever cannot prove the room key gets no answer at all, only a closed connection.</summary>
    /// <param name="rooms">The one to dial, or when answering all whose key is accepted.</param>
    public static Task<(SecureChannel Channel, Room? Room)> OpenMemberAsync(Wire wire, IReadOnlyList<Room> rooms, bool dialed, CancellationToken ct) =>
        OpenAsync(wire, MemberMode, rooms, null, dialed, ct);

    public static Task<(SecureChannel Channel, Room? Room)> OpenMemberAsync(Socket socket, IReadOnlyList<Room> rooms, bool dialed, CancellationToken ct) =>
        OpenMemberAsync(Wire.Of(socket), rooms, dialed, ct);

    /// <summary>Between a newcomer and the host of an invite. The code is proved by the first frame, newcomer first.</summary>
    public static async Task<SecureChannel> OpenInviteAsync(Socket socket, byte[] inviteKey, bool dialed, CancellationToken ct) =>
        (await OpenAsync(Wire.Of(socket), InviteMode, [], inviteKey, dialed, ct)).Channel;

    /// <summary>What a dialing stranger wants, read without taking it off the socket.</summary>
    public static async Task<bool> WantsInviteAsync(Socket socket, CancellationToken ct)
    {
        var head = new byte[5];
        int got;
        while ((got = await socket.ReceiveAsync(head, SocketFlags.Peek, ct)) < 5)
        {
            if (got == 0) throw new EndOfStreamException();
            await Task.Delay(20, ct);
        }
        if (!head.AsSpan(0, 4).SequenceEqual(Magic)) throw new InvalidDataException("Not this protocol.");
        return head[4] == InviteMode;
    }

    static async Task<(SecureChannel Channel, Room? Room)> OpenAsync(Wire wire, byte mode, IReadOnlyList<Room> rooms, byte[]? inviteKey, bool dialed, CancellationToken ct)
    {
        var stream = wire.Stream;
        using var mine = new EphemeralKey();
        var hello = new byte[PrologueSize];
        Magic.CopyTo(hello, 0);
        hello[4] = mode;
        mine.WritePublic(hello.AsSpan(5));

        var other = new byte[PrologueSize];
        Room? room = null;
        var secret = new byte[48 + 32];
        try
        {
            if (dialed)
            {
                mine.Offer(hello.AsSpan(KemOffset, EphemeralKey.KemSize));
                room = mode == MemberMode ? rooms[0] : null;
                Prove(room?.DialKey, hello, []);
                await stream.WriteAsync(hello, ct);
                await stream.ReadExactlyAsync(other, ct);
                CheckHead(other, mode);
                if (room is not null && !Proves(room.DialKey, other, hello)) throw new WrongKeyException();
                mine.Finish(other.AsSpan(KemOffset, EphemeralKey.KemSize), secret.AsSpan(48));
            }
            else
            {
                await stream.ReadExactlyAsync(other, ct);
                CheckHead(other, mode);
                if (mode == MemberMode) room = rooms.FirstOrDefault(r => Proves(r.DialKey, other, [])) ?? throw new WrongKeyException();
                EphemeralKey.Answer(other.AsSpan(KemOffset, EphemeralKey.KemSize), hello.AsSpan(KemOffset, EphemeralKey.KemSize), secret.AsSpan(48));
                Prove(room?.DialKey, hello, other);
                await stream.WriteAsync(hello, ct);
            }

            var ecdh = mine.Agree(other.AsSpan(5, Primitives.PointSize));
            if (ecdh.Length != 48) throw new CryptographicException("Invalid P-384 shared secret.");
            ecdh.CopyTo(secret, 0);
            CryptographicOperations.ZeroMemory(ecdh);
            var (first, second) = dialed ? (hello, other) : (other, hello);
            byte[] transcript = SHA384.HashData([.. first, .. second]);
            var keys = HKDF.DeriveKey(HashAlgorithmName.SHA384, secret, 64, room?.Key ?? inviteKey!, transcript);
            try
            {
                var send = dialed ? 0 : 32;
                return (new SecureChannel(wire, keys.AsSpan(send, 32), keys.AsSpan(32 - send, 32), transcript), room);
            }
            finally { CryptographicOperations.ZeroMemory(keys); }
        }
        finally { CryptographicOperations.ZeroMemory(secret); }
    }

    /// <summary>The proof covers this side's message and, for the answer, the one it answers.</summary>
    static byte[] Proof(byte[] key, byte[] message, byte[] answered) =>
        HMACSHA384.HashData(key, (byte[])[.. message.AsSpan(0, PrologueSize - ProofSize), .. answered]);

    static void Prove(byte[]? key, byte[] message, byte[] answered)
    {
        // Invites carry random bytes there: a proof of the short code would be something to guess against.
        if (key is null) RandomNumberGenerator.Fill(message.AsSpan(PrologueSize - ProofSize));
        else Proof(key, message, answered).CopyTo(message, PrologueSize - ProofSize);
    }

    static void CheckHead(byte[] message, byte mode)
    {
        if (!message.AsSpan(0, 4).SequenceEqual(Magic) || message[4] != mode) throw new InvalidDataException("Not this protocol.");
    }

    static bool Proves(byte[] key, byte[] message, byte[] answered) =>
        CryptographicOperations.FixedTimeEquals(Proof(key, message, answered), message.AsSpan(PrologueSize - ProofSize));

    public async Task SendAsync(byte type, ReadOnlyMemory<byte> body, CancellationToken ct)
    {
        if (body.Length + 1 > MaxPlain) throw new ArgumentException("Frame too large.");
        await sendLock.WaitAsync(ct);
        try
        {
            await stream.WriteAsync(sendFrame.AsMemory(0, Seal(type, body.Span)), ct);
        }
        finally { sendLock.Release(); }
    }

    int Seal(byte type, ReadOnlySpan<byte> body)
    {
        // Encrypts in place: the frame is length (also authenticated), ciphertext, tag.
        var size = body.Length + 1;
        var header = sendFrame.AsSpan(0, 4);
        BinaryPrimitives.WriteInt32BigEndian(header, size + TagSize);
        var text = sendFrame.AsSpan(4, size);
        text[0] = type;
        body.CopyTo(text[1..]);
        Span<byte> nonce = stackalloc byte[12];
        nonce[..4].Clear();
        BinaryPrimitives.WriteUInt64BigEndian(nonce[4..], sent++);
        sendKey.Encrypt(nonce, text, text, sendFrame.AsSpan(4 + size, TagSize), header);
        return 4 + size + TagSize;
    }

    /// <summary>The returned memory is valid until the next call.</summary>
    public async Task<(byte Type, ReadOnlyMemory<byte> Body)> ReceiveAsync(CancellationToken ct)
    {
        var header = new byte[4];
        await stream.ReadExactlyAsync(header, ct);
        var size = BinaryPrimitives.ReadInt32BigEndian(header) - TagSize;
        if (size is < 1 or > MaxPlain) throw new InvalidDataException("Bad frame length.");
        await stream.ReadExactlyAsync(receiveFrame.AsMemory(0, size + TagSize), ct);
        Open(header, size);
        return (plain[0], plain.AsMemory(1, size - 1));
    }

    void Open(byte[] header, int size)
    {
        Span<byte> nonce = stackalloc byte[12];
        nonce[..4].Clear();
        BinaryPrimitives.WriteUInt64BigEndian(nonce[4..], received);
        try
        {
            receiveKey.Decrypt(nonce, receiveFrame.AsSpan(0, size), receiveFrame.AsSpan(size, TagSize), plain.AsSpan(0, size), header);
        }
        catch (CryptographicException) when (received == 0)
        {
            throw new WrongKeyException();
        }
        received++;
    }

    // The AES objects are left to the finalizer: a send may still be running on another thread.
    public void Dispose() => wire.Close();
}
