using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ClipRoom.Core;

static class FrameType
{
    public const byte Hello = 1, Ping = 2, ClipStart = 3, ClipData = 4, Bye = 5, Knock = 6, Welcome = 7,
        Wait = 8, Refused = 9, Left = 10, Move = 11, Removed = 12,
        // Files, to one device. Older versions skip frame types they do not know, and are never sent these anyway.
        FileBegin = 13, FileStart = 14, FileData = 15, FileEnd = 16, FileCancel = 17,
        // Skipped by older versions as well, which still count them as a sign of life.
        Peers = 18, Pong = 19,
        // Between two devices that cannot reach each other, through one that reaches both: to it, and from it. See RelayStream.
        RelayTo = 20, RelayFrom = 21;
}

/// <param name="Signature">By the key of the device, over this very connection: see <see cref="PeerLink"/>.</param>
/// <param name="Files">It takes files (0.3 and later).</param>
/// <param name="Udp">Where it listens for announcements; 0 from versions that do not say, which all use the usual port.</param>
/// <param name="Tcp">The same for connections.</param>
/// <param name="Relay">It passes on what others send each other, and takes connections that come that way.</param>
sealed record HelloMessage(Guid Device, Guid Session, string Name, string Platform, byte[] PublicKey, byte[]? Signature = null, bool Files = false, int Udp = 0, int Tcp = 0, bool Relay = false, byte[]? Upgrade = null);

/// <summary>Files follow, each as FileStart and FileData frames, then FileEnd.</summary>
sealed record FileBeginMessage(Guid Id, string Name, int Count, long Size);
sealed record FileStartMessage(string Path, long Size);
sealed record FileIdMessage(Guid Id);

/// <summary>The other devices the sender is connected to, and where: they may not hear each other. Replaces the list before.</summary>
sealed record PeersMessage(PeerAddress[] Peers);
/// <param name="Relay">It takes connections that come through another device.</param>
public sealed record PeerAddress(Guid Device, string Ip, int Udp, int Tcp = 0, bool Relay = false);

/// <summary>Where a device takes announcements and connections.</summary>
sealed record Place(IPAddress Ip, int Udp, int Tcp)
{
    /// <summary>With the usual ports where none are given.</summary>
    public static Place Of(IPAddress ip, int udp, int tcp) =>
        new(ip, udp is > 0 and <= 65535 ? udp : NodeOptions.DefaultUdpPort, tcp is > 0 and <= 65535 ? tcp : NodeOptions.DefaultTcpPort);
}

/// <summary>Who is asking to come in, for the person who decides.</summary>
sealed record KnockMessage(Guid Device, string Name, string Platform);

sealed record ClipStartMessage(long Time, Guid Origin, string OriginName, ClipKind Kind, int Size);

/// <summary>The room itself, handed to a device that proved the invite code.</summary>
sealed record WelcomeMessage(string Name, byte[] Key, int Epoch = 0);

/// <summary>A device was removed: the new key, for those who stay, and who they are.</summary>
sealed record MoveMessage(string Name, byte[] Key, int Epoch, KnownDevice[] Members, KnownDevice[] Removed, byte[][] Past);

/// <summary>
/// What goes over UDP. Strangers can read only this much:
/// "query": someone outside any room is looking. "invite": a room is open right now, with its name and that of the inviting device.
/// "knock": the answer to an invite, so that a host behind a firewall can do the dialing.
/// "room": talk between members, sealed. Without the room key it is random bytes, different each time.
/// </summary>
sealed record Packet(string App, string Type, Guid Invite = default, string? Name = null, int Port = 0, bool Standing = false, string? Host = null, byte[]? Sealed = null)
{
    public const string AppId = "cliproom/3";

    public static Packet Seal(Room room, MemberBeacon beacon)
    {
        var plain = JsonSerializer.SerializeToUtf8Bytes(beacon, Json.Default.MemberBeacon);
        var data = new byte[12 + plain.Length + 16];
        RandomNumberGenerator.Fill(data.AsSpan(0, 12));
        lock (room.BeaconKey) room.BeaconKey.Encrypt(data.AsSpan(0, 12), plain, data.AsSpan(12, plain.Length), data.AsSpan(12 + plain.Length));
        return new Packet(AppId, "room", Sealed: data);
    }

    /// <summary>Null when it belongs to some other room.</summary>
    public MemberBeacon? Open(Room room)
    {
        if (Sealed is not { Length: > 28 } data) return null;
        var plain = new byte[data.Length - 28];
        try { lock (room.BeaconKey) room.BeaconKey.Decrypt(data.AsSpan(0, 12), data.AsSpan(12, plain.Length), data.AsSpan(12 + plain.Length), plain); }
        catch (CryptographicException) { return null; }
        return JsonSerializer.Deserialize(plain, Json.Default.MemberBeacon);
    }
}

/// <param name="Session">Of this run of the app: a connection made with another one is dead.</param>
/// <param name="With">Short ids of the devices it has a direct connection to. Who thinks to have one and is not named here has a dead one. Null from versions that do not say.</param>
sealed record MemberBeacon(Guid Device, int Port, bool Bye = false, Guid Session = default, string? With = null)
{
    const int IdSize = 8;
    static string Short(Guid id) => id.ToString("N")[..IdSize];
    public static string Name(IEnumerable<Guid> ids) => string.Concat(ids.Select(Short));
    public bool Names(Guid id)
    {
        for (var i = 0; With is not null && i + IdSize <= With.Length; i += IdSize)
            if (With.AsSpan(i, IdSize).SequenceEqual(Short(id))) return true;
        return false;
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault)]
[JsonSerializable(typeof(HelloMessage))]
[JsonSerializable(typeof(ClipStartMessage))]
[JsonSerializable(typeof(WelcomeMessage))]
[JsonSerializable(typeof(KnockMessage))]
[JsonSerializable(typeof(MoveMessage))]
[JsonSerializable(typeof(PeersMessage))]
[JsonSerializable(typeof(FileBeginMessage))]
[JsonSerializable(typeof(FileStartMessage))]
[JsonSerializable(typeof(FileIdMessage))]
[JsonSerializable(typeof(Packet))]
[JsonSerializable(typeof(MemberBeacon))]
[JsonSerializable(typeof(SavedState))]
partial class Json : JsonSerializerContext;
