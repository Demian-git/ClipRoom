using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ClipRoom.Core;

static class FrameType
{
    public const byte Hello = 1, Ping = 2, ClipStart = 3, ClipData = 4, Bye = 5, Knock = 6, Welcome = 7;
}

sealed record HelloMessage(Guid Device, Guid Session, string Name, string Platform);

sealed record ClipStartMessage(long Time, Guid Origin, string OriginName, ClipKind Kind, int Size);

/// <summary>The room itself, handed to a device that proved the invite code.</summary>
sealed record WelcomeMessage(string Name, byte[] Key);

/// <summary>
/// What goes over UDP. Strangers can read only this much:
/// "query": someone outside any room is looking. "invite": a room is open right now, with its name and that of the inviting device.
/// "knock": the answer to an invite, so that a host behind a firewall can do the dialing.
/// "room": talk between members, sealed. Without the room key it is random bytes, different each time.
/// </summary>
sealed record Packet(string App, string Type, Guid Invite = default, string? Name = null, int Port = 0, bool Standing = false, string? Host = null, byte[]? Sealed = null)
{
    public const string AppId = "cliproom/1";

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

sealed record MemberBeacon(Guid Device, int Port, bool Bye = false);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault)]
[JsonSerializable(typeof(HelloMessage))]
[JsonSerializable(typeof(ClipStartMessage))]
[JsonSerializable(typeof(WelcomeMessage))]
[JsonSerializable(typeof(Packet))]
[JsonSerializable(typeof(MemberBeacon))]
[JsonSerializable(typeof(SavedState))]
partial class Json : JsonSerializerContext;
