using System.Text.Json;

namespace ClipRoom.Core;

public sealed record SavedInvite(Guid Id, string Code);

public sealed record SavedSshKey(string Name, string Line);

/// <summary>
/// What survives a restart. Clips are never written to disk.
/// A value that the file of an older version does not have arrives as null, whatever it is set to here.
/// </summary>
public sealed record SavedState
{
    public Guid DeviceId { get; init; } = Guid.NewGuid();
    public string? DeviceName { get; init; }
    /// <summary>The key pair that other members recognise this device by.</summary>
    public byte[]? Secret { get; init; }
    public byte[]? PublicKey { get; init; }
    public byte[]? Upgrade { get; init; }
    public Room? Room { get; init; }
    public KnownDevice[] Known { get; init; } = [];
    public KnownDevice[] Removed { get; init; } = [];
    public Room[] Past { get; init; } = [];
    /// <summary>Where the others were last: after a restart two phones may have no other way to find each other.</summary>
    public PeerAddress[] Places { get; init; } = [];
    /// <summary>The standing invite, so that the code stays the same.</summary>
    public SavedInvite? Invite { get; init; }
    /// <summary>An address typed by hand, for networks that block broadcast.</summary>
    public string? Address { get; init; }
    public bool Paused { get; init; }
    /// <summary>Where received files go, when not the usual Downloads.</summary>
    public string? FilesFolder { get; init; }
    /// <summary>A phone sends each screenshot it takes, as if copied.</summary>
    public bool SendScreenshots { get; init; }
    /// <summary>Where the SSH keys listed on the PC lie, without ".pub". Only the places: the keys stay in their files.</summary>
    public string[] SshKeys { get => field ?? []; init; }
    /// <summary>The same list on a phone, where files move and are not always within reach: the public keys themselves.</summary>
    public SavedSshKey[] SshPublicKeys { get => field ?? []; init; }
}

public sealed class StateStore(string path)
{
    public SavedState Load()
    {
        try
        {
            if (File.Exists(path) && JsonSerializer.Deserialize(File.ReadAllBytes(path), Json.Default.SavedState) is { } state)
                return state;
        }
        catch (Exception e) when (e is JsonException or ArgumentException or IOException or UnauthorizedAccessException) { /* start fresh */ }
        var fresh = new SavedState();
        Save(fresh);
        return fresh;
    }

    public void Save(SavedState state)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".tmp";
        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
        // It holds the room key.
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using (var file = new FileStream(temp, options))
            JsonSerializer.Serialize(file, state, Json.Default.SavedState);
        File.Move(temp, path, overwrite: true);
    }
}
