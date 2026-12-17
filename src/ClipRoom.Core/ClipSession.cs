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
        var options = new NodeOptions { DeviceId = state.DeviceId, DeviceName = state.DeviceName ?? defaultName, Platform = platform };
        Node = new ClipNode(adjust?.Invoke(options) ?? options);
        Node.Changed += () => Changed?.Invoke();
        Node.ClipReceived += clip => { if (!Paused) Apply?.Invoke(clip); };
        if (state.Room is { } room)
        {
            Node.Enter(room);
            if (state.Invite is { } open) _ = Node.InviteAsync(() => Invite.Reopen(open));
        }
        Node.SetAddress(ClipNode.ParseAddress(state.Address));
        Node.Start();
    }

    public bool Paused { get { lock (gate) return state.Paused; } }
    public string? Address { get { lock (gate) return state.Address; } }

    // ---- New versions ----

    public Update? Newer { get; private set; }

    /// <summary>Looks now and then once a day. Nothing is installed without being asked.</summary>
    public void WatchForUpdates(Updater updater) => _ = Task.Run(async () =>
    {
        while (true)
        {
            try { await CheckForUpdate(updater); } catch { /* offline, or no release yet */ }
            await Task.Delay(TimeSpan.FromHours(24));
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
        var room = Room.Create(name);
        Node.Enter(room);
        Update(s => s with { Room = room, Invite = null });
        await Node.InviteAsync();
    }

    /// <summary>Show a new code: for ten minutes, or until <see cref="EndInvite"/> when standing.</summary>
    public async Task InviteAsync(bool standing)
    {
        if (await Node.InviteAsync(standing) is not { } made) return;
        Update(s => s with { Invite = standing ? new SavedInvite(made.Id, made.Code) : null });
    }

    public void EndInvite()
    {
        Node.EndInvite();
        Update(s => s with { Invite = null });
    }

    public async Task<JoinResult> JoinAsync(NearbyRoom target, string code)
    {
        var (result, room) = await Node.JoinAsync(target, code);
        if (room is not null) Update(s => s with { Room = room, Invite = null });
        return result;
    }

    public async Task<JoinResult> JoinAsync(Ticket ticket)
    {
        var (result, room) = await Node.JoinAsync(ticket);
        if (room is null) return result;
        Update(s => s with { Room = room, Invite = null });
        // This network hides devices from each other, so remember where the host is.
        if (ticket.Host is { } host && !Node.Heard(ticket.Invite)) SetAddress($"{host}:{ticket.UdpPort}");
        return result;
    }

    public void Leave()
    {
        Node.Leave();
        Update(s => s with { Room = null, Invite = null });
    }

    public void SetPaused(bool paused) => Update(s => s with { Paused = paused });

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
    public bool Copied(ClipContent content, DateTimeOffset? at = null) => !Paused && Node.Publish(content, at);

    public void Dispose() => Node.Dispose();
}
