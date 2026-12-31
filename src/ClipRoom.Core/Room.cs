using System.Security.Cryptography;
using System.Text;

namespace ClipRoom.Core;

/// <summary>
/// A room is its key: 256 random bits that only members have. It is never derived from anything a
/// person types, so there is nothing to guess.
/// </summary>
public sealed class Room
{
    public const int MaxNameLength = 30, KeySize = 32;

    public string Name { get; }
    public byte[] Key { get; }
    /// <summary>Grows each time a device is removed and the others move to a new key.</summary>
    public int Epoch { get; }

    /// <summary>Separate keys for separate jobs, all from the room key.</summary>
    internal AesGcm BeaconKey { get; }
    internal byte[] DialKey { get; }

    [System.Text.Json.Serialization.JsonConstructor]
    public Room(string name, byte[] key, int epoch = 0)
    {
        if (key.Length != KeySize) throw new ArgumentException("Bad room key.");
        Name = CleanName(name);
        Key = key;
        Epoch = epoch;
        BeaconKey = new AesGcm(Derive("cliproom beacon"), 16);
        DialKey = Derive("cliproom dial");
    }

    byte[] Derive(string job) => HKDF.DeriveKey(HashAlgorithmName.SHA384, Key, KeySize, info: Encoding.ASCII.GetBytes(job));

    public static Room Create(string name) => new(name, RandomNumberGenerator.GetBytes(KeySize));

    /// <summary>The same room behind a new lock.</summary>
    internal Room Rekeyed() => new(Name, RandomNumberGenerator.GetBytes(KeySize), Epoch + 1);

    public static string CleanName(string name)
    {
        var clean = new string(name.Where(c => !char.IsControl(c)).ToArray()).Trim();
        if (clean.Length > MaxNameLength) clean = clean[..MaxNameLength];
        return clean.Length == 0 ? "내 방" : clean;
    }
}

/// <summary>
/// An open door. The code only protects handing over the room key and is not the key itself.
/// For ten minutes 40 random bits are enough. A standing invite stays open until it is ended, so its
/// code has 60 bits: more than anyone can search through, however long it is open.
/// </summary>
public sealed class Invite
{
    static readonly TimeSpan DefaultLife = TimeSpan.FromMinutes(10), LockTime = TimeSpan.FromMinutes(1);
    /// <summary>A wrong code is tried twice before the newcomer believes it.</summary>
    const int MaxFailures = 20;

    public Guid Id { get; }
    public string Code { get; }
    /// <summary>Null for a standing invite.</summary>
    public DateTimeOffset? Until { get; }
    public bool Standing => Until is null;
    internal byte[] Key { get; }

    readonly Lock gate = new();
    readonly long endsAt = long.MaxValue;
    long lockedUntil;
    int failures;

    Invite(Guid id, string code, TimeSpan? life)
    {
        (Id, Code) = (id, code);
        Key = InviteCode.DeriveKey(code, id);
        if (life is not { } time) return;
        endsAt = Environment.TickCount64 + (long)time.TotalMilliseconds;
        Until = DateTimeOffset.Now + time;
    }

    // Slow on purpose (key stretching): call these off the UI thread.
    internal static Invite Short(TimeSpan? life = null) => new(Guid.NewGuid(), InviteCode.New(InviteCode.Length), life ?? DefaultLife);
    internal static Invite Open() => new(Guid.NewGuid(), InviteCode.New(InviteCode.StandingLength), null);
    internal static Invite Reopen(SavedInvite saved) => new(saved.Id, saved.Code, null);

    internal bool IsOver { get { lock (gate) return Environment.TickCount64 >= endsAt || !Standing && failures >= MaxFailures; } }
    internal bool TakesGuests { get { lock (gate) return !IsOver && Environment.TickCount64 >= lockedUntil; } }

    internal void Failed()
    {
        lock (gate)
        {
            if (++failures < MaxFailures || !Standing) return;
            failures = 0;
            lockedUntil = Environment.TickCount64 + (long)LockTime.TotalMilliseconds;
        }
    }
}

/// <summary>Eight characters, or twelve for a standing invite. No I, L, O or U, so it can be read aloud and typed.</summary>
public static class InviteCode
{
    const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
    const int Iterations = 200_000;
    public const int Length = 8, StandingLength = 12;

    internal static string New(int length) => RandomNumberGenerator.GetString(Alphabet, length);

    public static string Normalize(string input)
    {
        var sb = new StringBuilder(Length);
        foreach (var raw in input.ToUpperInvariant())
        {
            var c = raw switch { 'O' => '0', 'I' or 'L' => '1', _ => raw };
            if (Alphabet.Contains(c)) sb.Append(c);
        }
        return sb.ToString();
    }

    public static bool IsComplete(string input) => Normalize(input).Length is Length or StandingLength;

    /// <summary>All characters typed? The two kinds of invite differ in length.</summary>
    public static bool IsComplete(string input, NearbyRoom room) => Normalize(input).Length == room.CodeLength;

    public static string Format(string code) => string.Join('-', code.Chunk(4).Select(part => new string(part)));

    internal static byte[] DeriveKey(string code, Guid invite) =>
        Primitives.Stretch(Encoding.ASCII.GetBytes(Normalize(code)), invite.ToByteArray(bigEndian: true), Iterations);
}
