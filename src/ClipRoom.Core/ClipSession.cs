namespace ClipRoom.Core;

/// <summary>What both apps do with a node: remember the room, pause, rename. The apps add screen and clipboard.</summary>
public sealed class ClipSession : IDisposable
{
    readonly StateStore store;
    readonly Lock gate = new();
    SavedState state;

    public ClipNode Node { get; }
    public event Action? Changed;
    /// <summary>Put this on the clipboard, unless <see cref="IsLatest"/> says it was overtaken.</summary>
    public event Action<Clip>? Apply;

    public ClipSession(string statePath, string platform, string defaultName, Func<NodeOptions, NodeOptions>? adjust = null)
    {
        store = new StateStore(statePath);
        state = store.Load();
        if (state.Secret is null || state.PublicKey is null || state.PublicKey.Length == DeviceIdentity.LegacyPublicSize)
        {
            var (secret, publicKey) = Primitives.NewIdentity();
            var proof = state.Secret is { } old && state.PublicKey is { Length: DeviceIdentity.LegacyPublicSize }
                ? DeviceIdentity.Upgrade(old, state.DeviceId, publicKey) : null;
            store.Save(state = state with { Secret = secret, PublicKey = publicKey, Upgrade = proof });
        }
        var options = new NodeOptions { DeviceId = state.DeviceId, DeviceName = state.DeviceName ?? defaultName, Platform = platform, Secret = state.Secret, PublicKey = state.PublicKey, Upgrade = state.Upgrade,
            Log = new ConnectionLog(Path.ChangeExtension(statePath, ".log")) };
        Node = new ClipNode(adjust?.Invoke(options) ?? options);
        Node.Changed += () => Changed?.Invoke();
        Node.ClipReceived += clip => { if (!Paused) Apply?.Invoke(clip); };
        if (state.Room is { } room)
        {
            Node.Enter(new Membership(room, state.Known, state.Removed, state.Past), state.Places);
            if (state.Invite is { } open) _ = Node.InviteAsync(() => Invite.Reopen(open));
        }
        Node.MembershipChanged += SaveMembership;
        Node.PlacesChanged += () => Update(s => s with { Places = [.. Node.Places] });
        Node.Evicted += room => { EvictedFrom = room.Name; Evicted?.Invoke(); Changed?.Invoke(); };
        Node.SetAddress(ClipNode.ParseAddress(state.Address));
        Node.Start();
    }

    /// <summary>The room this device was removed from, until it enters one again.</summary>
    public string? EvictedFrom { get; private set; }
    public event Action? Evicted;

    void SaveMembership() => Update(s =>
    {
        // Read while the state is locked, so that the last one to save has the newest.
        var m = Node.Membership;
        if (m is not null) EvictedFrom = null;
        return s with { Room = m?.Room, Known = [.. m?.Known ?? []], Removed = [.. m?.Removed ?? []], Past = [.. m?.Past ?? []], Places = [.. Node.Places],
            // It belongs to this key: a new one ends it.
            Invite = m is not null && s.Room is { } before && before.Key.AsSpan().SequenceEqual(m.Room.Key) ? s.Invite : null };
    });

    /// <summary>Let a waiting device in, or not. A refusal ends the invite.</summary>
    public void Answer(Guid guest, bool allow)
    {
        Node.Answer(guest, allow);
        if (!allow) Update(s => s with { Invite = null });
    }

    public void Remove(Guid device) => Node.Remove(device);

    public bool Paused { get { lock (gate) return state.Paused; } }
    public string? Address { get { lock (gate) return state.Address; } }

    // ---- New versions ----

    public Update? Newer { get; private set; }

    /// <summary>Looks now and then once a day. Nothing is installed without being asked.</summary>
    public void WatchForUpdates(Updater updater) => _ = Task.Run(async () =>
    {
        while (true)
        {
            var pause = TimeSpan.FromHours(24);
            try { await CheckForUpdate(updater); } catch { pause = TimeSpan.FromMinutes(15); /* offline, or no release yet */ }
            await Task.Delay(pause);
        }
    });

    public async Task<Update?> CheckForUpdate(Updater updater)
    {
        var found = await updater.CheckAsync();
        Newer = found;
        Changed?.Invoke();
        return found;
    }

    public bool IsLatest(Clip clip) => Node.Latest?.Stamp == clip.Stamp;

    void Update(Func<SavedState, SavedState> change)
    {
        lock (gate)
        {
            state = change(state);
            try { store.Save(state); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* works until the restart */ }
        }
        Changed?.Invoke();
    }

    public async Task CreateAsync(string name)
    {
        Node.Enter(Room.Create(name));
        await Node.InviteAsync();
    }

    /// <summary>Show a new code: for ten minutes, or until <see cref="EndInvite"/> when standing.</summary>
    public async Task InviteAsync(bool standing)
    {
        if (await Node.InviteAsync(standing) is not { } made) return;
        Update(s => s with { Invite = standing && Node.Invite == made ? new SavedInvite(made.Id, made.Code) : null });
    }

    public void EndInvite()
    {
        Node.EndInvite();
        Update(s => s with { Invite = null });
    }

    public async Task<JoinResult> JoinAsync(NearbyRoom target, string code)
    {
        return (await Node.JoinAsync(target, code)).Result;
    }

    public async Task<JoinResult> JoinAsync(Ticket ticket)
    {
        var (result, room) = await Node.JoinAsync(ticket);
        if (room is null) return result;
        // This network hides devices from each other, so remember where the host is.
        if (ticket.Host is { } host && !Node.Heard(ticket.Invite)) SetAddress($"{host}:{ticket.UdpPort}");
        return result;
    }

    public void Leave()
    {
        Node.Leave();
    }

    public void SetPaused(bool paused) => Update(s => s with { Paused = paused });

    /// <summary>Chosen by the user; null for the default.</summary>
    public string? FilesFolder { get { lock (gate) return state.FilesFolder; } }
    public void SetFilesFolder(string? folder) => Update(s => s with { FilesFolder = folder });

    public bool SendScreenshots { get { lock (gate) return state.SendScreenshots; } }
    public void SetSendScreenshots(bool on) => Update(s => s with { SendScreenshots = on });

    public IReadOnlyList<string> SshKeys { get { lock (gate) return state.SshKeys; } }
    public void SetSshKeys(IEnumerable<string> paths) => Update(s => s with { SshKeys = [.. paths] });

    public IReadOnlyList<SavedSshKey> SshPublicKeys { get { lock (gate) return state.SshPublicKeys; } }
    public void RemoveSshPublicKey(SavedSshKey key) => Update(s => s with { SshPublicKeys = [.. s.SshPublicKeys.Where(k => k != key)] });

    /// <summary>False when the key is in the list already, under any name.</summary>
    public bool AddSshPublicKey(string name, SshPublicKey key)
    {
        var added = false;
        Update(s =>
        {
            added = !s.SshPublicKeys.Any(k => SshPublicKey.Parse(k.Line)?.Fingerprint == key.Fingerprint);
            return added ? s with { SshPublicKeys = [.. s.SshPublicKeys, new(name, key.Line)] } : s;
        });
        return added;
    }

    /// <summary>False when the text is no address. Empty clears it.</summary>
    public bool SetAddress(string text)
    {
        var parsed = ClipNode.ParseAddress(text);
        if (parsed is null && !string.IsNullOrWhiteSpace(text)) return false;
        Update(s => s with { Address = parsed?.ToString() });
        Node.SetAddress(parsed);
        return true;
    }

    public void Rename(string name)
    {
        name = Room.CleanName(name);
        if (name == Node.DeviceName) return;
        Node.DeviceName = name;
        Update(s => s with { DeviceName = name });
        // The name is told once per connection.
        Node.Reconnect();
    }

    /// <summary>Something was copied on this device.</summary>
    public bool Copied(ClipContent content, DateTimeOffset? at = null, bool taken = false) => !Paused && Node.Publish(content, at, taken);

    public void Dispose() => Node.Dispose();
}
