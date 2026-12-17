using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace ClipRoom.Core;

public sealed record NodeOptions
{
    public required Guid DeviceId { get; init; }
    public required string DeviceName { get; init; }
    public required string Platform { get; init; }
    public int UdpPort { get; init; } = 47810;
    public int TcpPort { get; init; } = 47811;
    public bool Broadcast { get; init; } = true;
    public IPAddress Bind { get; init; } = IPAddress.Any;
    public TimeSpan BeaconEvery { get; init; } = TimeSpan.FromSeconds(4);
}

/// <summary>A room that is inviting right now. Rooms that are not stay invisible.</summary>
public sealed record NearbyRoom(Guid Invite, string Name, string Host, bool Standing = false)
{
    public int CodeLength => Standing ? InviteCode.StandingLength : InviteCode.Length;
}
public sealed record Member(Guid Id, string Name, string Platform);
public enum JoinResult { Joined, WrongCode, Unreachable }

/// <summary>
/// This device in the network. Outside a room it lists rooms that are inviting; inside one it keeps a direct
/// connection to every other member and passes the newest clip around. No device is special.
/// Events come on background threads.
/// </summary>
public sealed class ClipNode : IDisposable
{
    const int HistorySize = 20;
    static readonly TimeSpan SightingLife = TimeSpan.FromSeconds(14);

    sealed record Seen(NearbyRoom Room, int Port, IPEndPoint From, long At);
    sealed record Attempt(Guid Invite, byte[] Key, TaskCompletionSource<(JoinResult, Room?)> Done);

    readonly NodeOptions options;
    readonly Guid session = Guid.NewGuid();
    readonly Lock gate = new();
    readonly Discovery discovery;
    readonly Socket listener;
    readonly int tcpPort;
    readonly CancellationTokenSource stop = new();

    readonly Dictionary<Guid, Seen> invites = [];
    readonly Dictionary<Guid, PeerLink> links = [];
    readonly HashSet<Guid> dialing = [];
    readonly HashSet<IPEndPoint> knocking = [];
    readonly Dictionary<IPEndPoint, long> answered = [];
    readonly List<Clip> history = [];
    IReadOnlyList<NearbyRoom> lastNearby = [];
    string name;
    IPEndPoint? manual;
    Room? room;
    CancellationTokenSource roomStop = new();
    Invite? invite;
    readonly SemaphoreSlim hurry = new(0, 1);
    long hurryUntil;
    Attempt? attempt;
    Clip? current;

    /// <summary>Room, members, nearby rooms or history changed.</summary>
    public event Action? Changed;
    /// <summary>Another device copied something: put it on this clipboard.</summary>
    public event Action<Clip>? ClipReceived;

    public ClipNode(NodeOptions options)
    {
        this.options = options;
        name = options.DeviceName;
        listener = Listen(options);
        tcpPort = ((IPEndPoint)listener.LocalEndPoint!).Port;
        try { discovery = new Discovery(options.Bind, options.UdpPort, options.Broadcast); }
        catch { listener.Dispose(); throw; }
        discovery.Received += OnPacket;
    }

    static Socket Listen(NodeOptions options)
    {
        // The fixed port helps people who write firewall rules; any other port works as well.
        foreach (var port in new[] { options.TcpPort, 0 })
        {
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                socket.Bind(new IPEndPoint(options.Bind, port));
                socket.Listen(16);
                return socket;
            }
            catch (SocketException) when (port != 0) { socket.Dispose(); }
        }
        throw new InvalidOperationException("No free port.");
    }

    public void Start()
    {
        discovery.Start();
        _ = Task.Run(AcceptLoop);
        _ = Task.Run(BeaconLoop);
    }

    // ---- State for the screen ----

    public int UdpPort => discovery.Port;
    public int TcpPort => tcpPort;
    public static string? LocalAddress => Discovery.LocalAddress();

    public Room? Room { get { lock (gate) return room; } }

    /// <summary>The invite this device shows at the moment, if it is still open.</summary>
    public Invite? Invite { get { lock (gate) return OpenInvite(); } }

    /// <summary>The same for a QR code.</summary>
    public Ticket? Ticket => Invite is { } open
        ? new Ticket(open.Id, open.Code, IPAddress.TryParse(LocalAddress, out var ip) ? ip : null, tcpPort, UdpPort) : null;

    public IReadOnlyList<Member> Members
    {
        get { lock (gate) return [.. links.Values.Select(l => new Member(l.Peer.Device, l.Peer.Name, l.Peer.Platform)).OrderBy(m => m.Name, StringComparer.CurrentCulture)]; }
    }

    public IReadOnlyList<NearbyRoom> NearbyRooms { get { lock (gate) return Nearby(); } }
    public IReadOnlyList<Clip> History { get { lock (gate) return [.. history]; } }

    /// <summary>The clip the room has settled on. Check it before touching the clipboard: events can overtake each other.</summary>
    public Clip? Latest { get { lock (gate) return current; } }

    public string DeviceName
    {
        get { lock (gate) return name; }
        set { lock (gate) name = value; }
    }

    IReadOnlyList<NearbyRoom> Nearby()
    {
        var now = Environment.TickCount64;
        return [.. invites.Values.Where(s => now - s.At < SightingLife.TotalMilliseconds).Select(s => s.Room)
            .OrderBy(r => r.Name, StringComparer.CurrentCulture).ThenBy(r => r.Invite)];
    }

    Invite? OpenInvite() => invite is { IsOver: false } ? invite : null;

    // ---- Room ----

    /// <summary>Enter a room whose key is known: one just created, just joined, or saved last time.</summary>
    public void Enter(Room next)
    {
        Leave();
        lock (gate) room = next;
        Hurry();
        Changed?.Invoke();
    }

    /// <summary>Let others in: for ten minutes, or (standing) until <see cref="EndInvite"/>. Any member can do this.</summary>
    public Task<Invite?> InviteAsync(bool standing = false) => InviteAsync(standing ? Core.Invite.Open : () => Core.Invite.Short());

    internal async Task<Invite?> InviteAsync(Func<Invite> make)
    {
        Room? target;
        lock (gate) target = room;
        if (target is null) return null;
        var made = await Task.Run(make);
        lock (gate)
        {
            if (room != target) return null;
            invite = made;
        }
        Hurry();
        Changed?.Invoke();
        return made;
    }

    public void EndInvite()
    {
        lock (gate) invite = null;
        Changed?.Invoke();
    }

    /// <summary>Show the code to the inviting device and, if it is right, enter the room it hands over.</summary>
    public Task<(JoinResult Result, Room? Room)> JoinAsync(NearbyRoom target, string code, TimeSpan? timeout = null) =>
        JoinAsync(target.Invite, code, null, timeout);

    /// <summary>With a scanned ticket: it knows the address, so the room need not be listed here.</summary>
    public Task<(JoinResult Result, Room? Room)> JoinAsync(Ticket ticket, TimeSpan? timeout = null) =>
        JoinAsync(ticket.Invite, ticket.Code, ticket, timeout);

    /// <summary>Was this invite heard over the network, not only scanned?</summary>
    internal bool Heard(Guid id) { lock (gate) return invites.ContainsKey(id); }

    async Task<(JoinResult Result, Room? Room)> JoinAsync(Guid target, string code, Ticket? ticket, TimeSpan? timeout)
    {
        var key = await Task.Run(() => InviteCode.DeriveKey(code, target));
        var mine = new Attempt(target, key, new(TaskCreationOptions.RunContinuationsAsynchronously));
        lock (gate) attempt = mine;
        var until = Environment.TickCount64 + (long)(timeout ?? TimeSpan.FromSeconds(12)).TotalMilliseconds;
        IPEndPoint? host = null;
        while (!mine.Done.Task.IsCompleted && Environment.TickCount64 < until)
        {
            Seen? seen;
            lock (gate) invites.TryGetValue(target, out seen);
            if (seen is null && ticket?.Host is { } ip)
                seen = new Seen(new NearbyRoom(target, "", ""), ticket.TcpPort, new IPEndPoint(ip, ticket.UdpPort), 0);
            if (seen is not null)
            {
                host = seen.From;
                Knock(target, host);
                _ = Task.Run(() => DialHost(seen, mine));
            }
            await Task.WhenAny(mine.Done.Task, Task.Delay(2000));
        }
        mine.Done.TrySetResult((JoinResult.Unreachable, null));
        var (result, joined) = await mine.Done.Task;
        lock (gate) if (attempt == mine) attempt = null;
        if (joined is not null)
        {
            Enter(joined);
            // Straight to the host as well, in case broadcast only works one way.
            if (host is not null) discovery.SendTo(Here(joined), host);
        }
        return (result, joined);
    }

    public void Leave()
    {
        List<PeerLink> open;
        Room left;
        lock (gate)
        {
            if (room is null) return;
            left = room;
            room = null;
            invite = null;
            current = null;
            history.Clear();
            open = [.. links.Values];
            links.Clear();
            dialing.Clear();
            roomStop.Cancel();
            roomStop = new CancellationTokenSource();
        }
        foreach (var link in open) _ = link.SayByeAsync();
        discovery.Broadcast(Packet.Seal(left, new MemberBeacon(options.DeviceId, tcpPort, Bye: true)));
        Changed?.Invoke();
    }

    /// <summary>Also look for members at this address, for networks that drop broadcast.</summary>
    public void SetAddress(IPEndPoint? address)
    {
        lock (gate) manual = address;
        Hurry();
    }

    /// <summary>"192.168.0.5" or "192.168.0.5:47810".</summary>
    public static IPEndPoint? ParseAddress(string? text) =>
        IPEndPoint.TryParse(text?.Trim() ?? "", out var e) && e.AddressFamily == AddressFamily.InterNetwork && text!.Count(c => c == '.') == 3
            ? new IPEndPoint(e.Address, e.Port == 0 ? 47810 : e.Port) : null;

    // ---- Clips ----

    /// <summary>Something was copied here. False when there is nothing to share.</summary>
    /// <param name="copiedAt">When it was copied, if that is only noticed later: it then yields to anything newer in the room.</param>
    public bool Publish(ClipContent content, DateTimeOffset? copiedAt = null)
    {
        if (content.Data.Length is 0 or > ClipContent.MaxBytes) return false;
        Clip clip;
        PeerLink[] to;
        lock (gate)
        {
            if (room is null) return false;
            // The same thing again, or the echo of a clip that was just put on this clipboard.
            if (current is not null && current.Content.SameAs(content)) return false;
            var now = DateTimeOffset.Now;
            var last = current?.Stamp.Time ?? 0;
            if (copiedAt is { } at && at.ToUnixTimeMilliseconds() <= last) return false;
            var time = Math.Max((copiedAt is { } a && a < now ? a : now).ToUnixTimeMilliseconds(), last + 1);
            clip = new Clip(new ClipStamp(time, options.DeviceId), name, content, now);
            Remember(clip);
            to = [.. links.Values];
        }
        foreach (var link in to) link.Send(clip);
        Changed?.Invoke();
        return true;
    }

    void OnClip(PeerLink link, Clip clip)
    {
        lock (gate)
        {
            if (!links.TryGetValue(link.Peer.Device, out var known) || known != link) return;
            if (current is not null && clip.Stamp.CompareTo(current.Stamp) <= 0) return;
            Remember(clip);
        }
        ClipReceived?.Invoke(clip);
        Changed?.Invoke();
    }

    void Remember(Clip clip)
    {
        current = clip;
        history.RemoveAll(c => c.Content.SameAs(clip.Content));
        history.Insert(0, clip);
        if (history.Count > HistorySize) history.RemoveAt(HistorySize);
    }

    // ---- Finding each other ----

    Packet Here(Room to) => Packet.Seal(to, new MemberBeacon(options.DeviceId, tcpPort));

    /// <summary>Tell the network about us now: at start, on a network change, on wake-up.</summary>
    public void Announce()
    {
        List<Packet> packets = [];
        IPEndPoint? extra;
        lock (gate)
        {
            if (room is null) packets.Add(new Packet(Packet.AppId, "query"));
            else packets.Add(Here(room));
            if (Invitation() is { } open) packets.Add(open);
            extra = manual;
        }
        foreach (var packet in packets)
        {
            discovery.Broadcast(packet);
            if (extra is not null) discovery.SendTo(packet, extra);
        }
    }

    Packet? Invitation() => room is not null && OpenInvite() is { } open
        ? new Packet(Packet.AppId, "invite", open.Id, room.Name, tcpPort, open.Standing, name) : null;

    void Knock(Guid on, IPEndPoint host) => discovery.SendTo(new Packet(Packet.AppId, "knock", on, Port: tcpPort), host);

    /// <summary>The network changed: old connections are dead even if they do not know it yet.</summary>
    public void Reconnect()
    {
        PeerLink[] open;
        lock (gate) open = [.. links.Values];
        foreach (var link in open) link.Dispose();
        Hurry();
    }

    /// <summary>Something changed: announce now, and again a few times soon, as single packets get lost on Wi-Fi.</summary>
    public void Hurry()
    {
        Volatile.Write(ref hurryUntil, Environment.TickCount64 + 3000);
        lock (hurry) if (hurry.CurrentCount == 0) hurry.Release();
    }

    async Task BeaconLoop()
    {
        while (!stop.IsCancellationRequested)
        {
            Announce();
            bool changed;
            lock (gate)
            {
                var now = Environment.TickCount64;
                foreach (var (id, s) in invites.ToArray())
                    if (now - s.At > SightingLife.TotalMilliseconds) invites.Remove(id);
                foreach (var (to, at) in answered.ToArray())
                    if (now - at > 5000) answered.Remove(to);
                changed = NearbyChanged();
                if (invite is { IsOver: true }) { invite = null; changed = true; }
            }
            if (changed) Changed?.Invoke();
            var soon = TimeSpan.FromMilliseconds(Math.Min(600, options.BeaconEvery.TotalMilliseconds));
            var pause = Environment.TickCount64 < Volatile.Read(ref hurryUntil) ? soon : options.BeaconEvery;
            try { await hurry.WaitAsync(pause, stop.Token); } catch (OperationCanceledException) { return; }
        }
    }

    bool NearbyChanged()
    {
        var now = Nearby();
        if (now.SequenceEqual(lastNearby)) return false;
        lastNearby = now;
        return true;
    }

    void OnPacket(Packet packet, IPEndPoint from)
    {
        var changed = false;
        Packet? reply = null;
        MemberBeacon? member = null;
        Guid? knock = null;
        Invite? asked = null;
        lock (gate)
        {
            switch (packet.Type)
            {
                case "query":
                    if (MayAnswer(from)) reply = Invitation();
                    break;
                case "invite" when packet is { Port: > 0 and <= 65535 } && packet.Invite != default && packet.Invite != invite?.Id:
                    // Strangers can send these, so their number is limited.
                    if (invites.Count >= 100 && !invites.ContainsKey(packet.Invite)) break;
                    invites[packet.Invite] = new Seen(new NearbyRoom(packet.Invite, Core.Room.CleanName(packet.Name ?? ""), Core.Room.CleanName(packet.Host ?? "다른 기기"), packet.Standing), packet.Port, from, Environment.TickCount64);
                    if (attempt?.Invite == packet.Invite) knock = packet.Invite;
                    changed = NearbyChanged();
                    break;
                case "knock" when packet is { Port: > 0 and <= 65535 }:
                    if (OpenInvite() is { TakesGuests: true } open && open.Id == packet.Invite) asked = open;
                    break;
                case "room" when room is not null:
                    member = packet.Open(room);
                    if (member is null || member.Device == options.DeviceId || member.Bye || member.Port is < 1 or > 65535 || links.ContainsKey(member.Device)) { member = null; break; }
                    // Answer straight back. A firewall that blocks strangers still lets in the reply to its
                    // own broadcast, so this is how a device behind one gets found.
                    if (MayAnswer(from)) reply = Here(room);
                    break;
            }
        }
        if (reply is not null) discovery.SendTo(reply, from);
        if (knock is { } on) Knock(on, from);
        if (asked is not null) DialNewcomer(asked, new IPEndPoint(from.Address, packet.Port));
        if (member is not null) Dial(member, from);
        if (changed) Changed?.Invoke();
    }

    bool MayAnswer(IPEndPoint from)
    {
        var now = Environment.TickCount64;
        if (answered.TryGetValue(from, out var last) ? now - last < 500 : answered.Count >= 1000) return false;
        answered[from] = now;
        return true;
    }

    // ---- Letting a newcomer in ----

    async Task DialHost(Seen host, Attempt mine)
    {
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
            limit.CancelAfter(5000);
            using var socket = await ConnectTo(new IPEndPoint(host.From.Address, host.Port), limit.Token);
            await AskIn(socket, mine, dialed: true, limit.Token);
        }
        catch { /* tried again until the time is up */ }
    }

    static async Task AskIn(Socket socket, Attempt mine, bool dialed, CancellationToken ct)
    {
        if (mine.Done.Task.IsCompleted) return;
        using var channel = await SecureChannel.OpenInviteAsync(socket, mine.Key, dialed, ct);
        await channel.SendAsync(FrameType.Knock, default, ct);
        try
        {
            var (type, body) = await channel.ReceiveAsync(ct);
            if (type != FrameType.Welcome || JsonSerializer.Deserialize(body.Span, Json.Default.WelcomeMessage) is not { } welcome) return;
            mine.Done.TrySetResult((JoinResult.Joined, new Room(welcome.Name, welcome.Key)));
        }
        // The host hangs up without a word when the code is wrong.
        catch (Exception e) when (e is WrongKeyException or EndOfStreamException or IOException { InnerException: SocketException { SocketErrorCode: SocketError.ConnectionReset } })
        {
            mine.Done.TrySetResult((JoinResult.WrongCode, null));
        }
    }

    void DialNewcomer(Invite open, IPEndPoint to)
    {
        lock (gate) if (knocking.Count >= 16 || !knocking.Add(to)) return;
        _ = Task.Run(async () =>
        {
            try
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                limit.CancelAfter(5000);
                // The newcomer dials as well; this only has to work when that does not.
                await Task.Delay(1000, limit.Token);
                using var socket = await ConnectTo(to, limit.Token);
                await LetIn(socket, open, dialed: true, limit.Token);
            }
            catch { /* it knocks again */ }
            finally { lock (gate) knocking.Remove(to); }
        });
    }

    async Task LetIn(Socket socket, Invite open, bool dialed, CancellationToken ct)
    {
        Room? target;
        using var channel = await SecureChannel.OpenInviteAsync(socket, open.Key, dialed, ct);
        // Nothing is sent before the other side has proved the code, so there is nothing to collect here.
        try { if ((await channel.ReceiveAsync(ct)).Type != FrameType.Knock) return; }
        catch (WrongKeyException) { open.Failed(); throw; }
        lock (gate) target = OpenInvite() == open && open.TakesGuests ? room : null;
        if (target is null) return;
        await channel.SendAsync(FrameType.Welcome, JsonSerializer.SerializeToUtf8Bytes(new WelcomeMessage(target.Name, target.Key), Json.Default.WelcomeMessage), ct);
        // Let the newcomer read it and hang up first.
        try { await channel.ReceiveAsync(ct); } catch { }
    }

    static async Task<Socket> ConnectTo(IPEndPoint to, CancellationToken ct)
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        try { await socket.ConnectAsync(to, ct); return socket; }
        catch { socket.Dispose(); throw; }
    }

    // ---- Connections ----

    HelloMessage Me() => new(options.DeviceId, session, name, options.Platform);

    /// <summary>
    /// Both sides may dial, since either may be behind a firewall. The smaller id goes first and the
    /// other waits a moment, so normally only one connection is made.
    /// </summary>
    void Dial(MemberBeacon to, IPEndPoint from)
    {
        Room target;
        CancellationToken ct;
        bool wait;
        lock (gate)
        {
            if (room is null || links.ContainsKey(to.Device) || !dialing.Add(to.Device)) return;
            target = room;
            ct = roomStop.Token;
            wait = options.DeviceId.CompareTo(to.Device) > 0;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                if (wait)
                {
                    await Task.Delay(800, ct);
                    lock (gate) if (links.ContainsKey(to.Device)) return;
                }
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
                limit.CancelAfter(4000);
                await Connect(await ConnectTo(new IPEndPoint(from.Address, to.Port), limit.Token), target, dialed: true, ct);
            }
            catch { /* the next beacon tries again */ }
            finally { lock (gate) if (room == target) dialing.Remove(to.Device); }
        });
    }

    async Task AcceptLoop()
    {
        using var slots = new SemaphoreSlim(32);
        while (!stop.IsCancellationRequested)
        {
            try
            {
                var socket = await listener.AcceptAsync(stop.Token);
                if (!slots.Wait(0)) { socket.Dispose(); continue; }
                _ = Task.Run(async () =>
                {
                    try { await Accept(socket); }
                    catch { socket.Dispose(); /* a stranger, or a wrong code */ }
                    finally { try { slots.Release(); } catch (ObjectDisposedException) { } }
                });
            }
            catch (OperationCanceledException) { return; }
            catch (ObjectDisposedException) { return; }
            catch (SocketException) { try { await Task.Delay(200, stop.Token); } catch { return; } }
        }
    }

    async Task Accept(Socket socket)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
        limit.CancelAfter(5000);
        var wantsInvite = await SecureChannel.WantsInviteAsync(socket, limit.Token);
        Room? target;
        Invite? open;
        Attempt? mine;
        CancellationToken ct;
        lock (gate) (target, open, mine, ct) = (room, OpenInvite(), attempt, roomStop.Token);
        if (!wantsInvite && target is not null) await Connect(socket, target, dialed: false, ct);
        else if (wantsInvite && mine is not null) await AskIn(socket, mine, dialed: false, limit.Token);
        else if (wantsInvite && open is { TakesGuests: true }) await LetIn(socket, open, dialed: false, limit.Token);
        else socket.Dispose();
    }

    async Task Connect(Socket socket, Room target, bool dialed, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(5000);
        HelloMessage me;
        lock (gate) me = Me();
        Register(await PeerLink.OpenAsync(socket, target, me, dialed, limit.Token), target);
    }

    void Register(PeerLink link, Room target)
    {
        PeerLink? old;
        Clip? latest;
        lock (gate)
        {
            if (room != target || link.Peer.Device == options.DeviceId) { link.Dispose(); return; }
            links.TryGetValue(link.Peer.Device, out old);
            if (old is not null && !Replaces(link, old)) { link.Dispose(); return; }
            links[link.Peer.Device] = link;
            link.ClipArrived += OnClip;
            link.Closed += OnClosed;
            latest = current;
        }
        old?.Dispose();
        link.Start();
        // Bring the other side up to date; it ignores this if it has something newer.
        if (latest is not null) link.Send(latest);
        Changed?.Invoke();
    }

    /// <summary>
    /// Two connections to one device: both ends must keep the same one. When they were opened together
    /// that is the one dialed by the smaller id; otherwise the new one, as the old one died unnoticed.
    /// </summary>
    bool Replaces(PeerLink link, PeerLink old)
    {
        if (old.Peer.Session != link.Peer.Session || link.OpenedAt - old.OpenedAt > 8000) return true;
        var iAmSmaller = options.DeviceId.CompareTo(link.Peer.Device) < 0;
        return link.Dialed == iAmSmaller;
    }

    void OnClosed(PeerLink link)
    {
        lock (gate)
        {
            if (!links.TryGetValue(link.Peer.Device, out var known) || known != link) return;
            links.Remove(link.Peer.Device);
        }
        // Perhaps only the network blinked: look for it right away.
        Hurry();
        Changed?.Invoke();
    }

    public void Dispose()
    {
        Leave();
        stop.Cancel();
        listener.Dispose();
        discovery.Dispose();
    }
}
