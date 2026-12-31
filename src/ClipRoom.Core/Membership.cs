namespace ClipRoom.Core;

/// <summary>A device met in this room, recognised by the SHA-384 digest of its key pair, or a v2 public key until first contact.</summary>
public sealed record KnownDevice(Guid Id, string Name, string Platform, byte[] PublicKey)
{
    internal bool Is(HelloMessage hello) => Id == hello.Device && DeviceIdentity.Matches(PublicKey, hello);
    internal static KnownDevice Of(HelloMessage hello) => new(hello.Device, Room.CleanName(hello.Name), hello.Platform, DeviceIdentity.Pin(hello.PublicKey));
}

/// <summary>
/// The room as this device knows it. Never changed in place. Removing a device means a new room key that only
/// the others get. Those that were off then still use an old key when they come back; it is kept to recognise
/// them, and their own key decides whether they are told the new one.
/// </summary>
public sealed record Membership(Room Room, IReadOnlyList<KnownDevice> Known, IReadOnlyList<KnownDevice> Removed, IReadOnlyList<Room> Past)
{
    internal const int MaxKnown = 50;
    const int MaxRemoved = 50, MaxPast = 8;

    public static Membership Of(Room room) => new(room, [], [], []);

    internal KnownDevice? Find(Guid id) => Known.FirstOrDefault(k => k.Id == id);

    /// <summary>Null when that id belongs to a device with another key, or the room is full.</summary>
    internal Membership? Meet(HelloMessage hello)
    {
        var met = KnownDevice.Of(hello);
        if (Find(hello.Device) is not { } before)
            // It has the current key, so if it was removed once, somebody has let it in again.
            return Known.Count >= MaxKnown ? null : this with { Known = [.. Known, met], Removed = [.. Removed.Where(r => r.Id != met.Id)] };
        if (!before.Is(hello)) return null;
        if (before.Name == met.Name && before.Platform == met.Platform && before.PublicKey.Length == met.PublicKey.Length) return this;
        return this with { Known = [.. Known.Select(k => k.Id == met.Id ? met : k)] };
    }

    internal Membership Forget(Guid id) => this with { Known = [.. Known.Where(k => k.Id != id)] };

    internal Membership Without(KnownDevice device) => new(Room.Rekeyed(), [.. Known.Where(k => k.Id != device.Id)],
        [.. Removed.Append(device).TakeLast(MaxRemoved)], [.. Past.Prepend(Room).Take(MaxPast)]);

    internal MoveMessage Describe(HelloMessage me) =>
        new(Room.Name, Room.Key, Room.Epoch, [.. Known, KnownDevice.Of(me)], [.. Removed], [.. Past.Select(p => p.Key)]);

    /// <summary>Null when the message is older than what is known here, or does not count this device in.</summary>
    internal Membership? MoveTo(MoveMessage move, HelloMessage me)
    {
        if (move.Key.Length != Room.KeySize || move.Members.Length > MaxKnown + 1 || move.Past.Any(p => p.Length != Room.KeySize)) return null;
        // Two devices removed someone at the same moment: everybody picks the same one of the two keys.
        var newer = move.Epoch != Room.Epoch ? move.Epoch > Room.Epoch : move.Key.AsSpan().SequenceCompareTo(Room.Key) > 0;
        if (!newer || !move.Members.Any(m => m.Is(me))) return null;
        // A peer may still have a v2 pin for another member. Keep our own verified
        // pins through a move and only upgrade them during a direct, signed Hello.
        var others = move.Members.Where(m => m.Id != me.Device).Select(m => Find(m.Id) ?? m);
        return new(new Room(move.Name, move.Key, move.Epoch), [.. others],
            [.. move.Removed.TakeLast(MaxRemoved)], [.. move.Past.Take(MaxPast).Select(p => new Room(move.Name, p))]);
    }
}
