using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace ClipRoom.Core;

public sealed record NodeOptions
{
    public required Guid DeviceId { get; init; }
    public required string DeviceName { get; init; }
    public required string Platform { get; init; }
    /// <summary>From <see cref="Primitives.NewIdentity"/>; made anew when null.</summary>
    public byte[]? Secret { get; init; }
    public byte[]? PublicKey { get; init; }
    public const int DefaultUdpPort = 47810;
    public int UdpPort { get; init; } = DefaultUdpPort;
    public const int DefaultTcpPort = 47811;
    public int TcpPort { get; init; } = DefaultTcpPort;
    public bool Broadcast { get; init; } = true;
    public IPAddress Bind { get; init; } = IPAddress.Any;
    public TimeSpan BeaconEvery { get; init; } = TimeSpan.FromSeconds(4);
    /// <summary>
    /// Also send the announcements to every address of the local network, one by one, while someone is
    /// missing. A firewall that drops what it did not ask for (Windows on a network it takes for public)
    /// still lets the answers in, and some Wi-Fi drops broadcasts between devices.
    /// </summary>
    public bool Sweep { get; init; }
    /// <summary>For phones: sweep only while the device is in use, and at most once a minute.</summary>
    public bool SweepSparingly { get; init; }
    /// <summary>Why devices connected or did not; kept in memory only when null.</summary>
    public ConnectionLog? Log { get; init; }
    /// <summary>For tests: a network that loses the packets from there.</summary>
    internal Func<IPEndPoint, bool>? Loses { get; init; }
    internal TimeSpan PingEvery { get; init; } = TimeSpan.FromSeconds(10);
    /// <summary>Long, as a phone that sleeps may be slow to answer. One that is gone is noticed by <see cref="UnheardLimit"/>.</summary>
    internal TimeSpan SilenceLimit { get; init; } = TimeSpan.FromSeconds(90);
    /// <summary>Nothing that is sent arrives, not even at the system of the other device.</summary>
    internal TimeSpan UnheardLimit { get; init; } = TimeSpan.FromSeconds(30);
    internal TimeSpan ProbeTime { get; init; } = TimeSpan.FromSeconds(8);
    /// <summary>How long two devices try to reach each other directly before a third one carries their connection.</summary>
    internal TimeSpan RelayAfter { get; init; } = TimeSpan.FromSeconds(6);
    /// <summary>For tests: a network that passes no connection to there.</summary>
    internal Func<IPEndPoint, bool>? Blocks { get; init; }
    /// <summary>For tests: a version from before relays.</summary>
    internal bool NoRelay { get; init; }
    /// <summary>For tests: like a phone whose processor sleeps, it never pings on its own, but still answers what arrives.</summary>
    internal bool Asleep { get; init; }
}

/// <summary>A room that is inviting right now. Rooms that are not stay invisible.</summary>
public sealed record NearbyRoom(Guid Invite, string Name, string Host, bool Standing = false)
{
    public int CodeLength => Standing ? InviteCode.StandingLength : InviteCode.Length;
}
public sealed record Member(Guid Id, string Name, string Platform);
/// <summary>Any device of this room, also one that is off.</summary>
/// <param name="Relayed">Connected through another device, as the network passes nothing between the two.</param>
public sealed record RoomDevice(Guid Id, string Name, string Platform, bool Connected, bool TakesFiles = false, bool Relayed = false);
/// <summary>A device that has the code and waits for someone to say yes.</summary>
public sealed record Guest(Guid Id, string Name, string Platform);
public enum JoinResult { Joined, WrongCode, Unreachable, Refused, NoAnswer }

/// <summary>
/// This device in the network. Outside a room it lists rooms that are inviting; inside one it keeps a direct
/// connection to every other member and passes the newest clip around. No device is special.
/// Events come on background threads.
/// </summary>
public sealed class ClipNode : IDisposable
{
    const int HistorySize = 20;
    /// <summary>Long, as Wi-Fi may drop several packets in a row and a room must not vanish while its code is typed.</summary>
    static readonly TimeSpan SightingLife = TimeSpan.FromSeconds(30);

    sealed record Seen(NearbyRoom Room, int Port, IPEndPoint From, long At);
    static readonly TimeSpan AnswerTime = TimeSpan.FromSeconds(60);
    const int MaxGuests = 4;

    sealed class Attempt(Guid invite, byte[] key)
    {
        public Guid Invite => invite;
        public byte[] Key => key;
        public TaskCompletionSource<(JoinResult, Room?)> Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        /// <summary>Connections on which the host said that it is asking its user.</summary>
        public int Waiting;
        /// <summary>Connections the host closed without a word.</summary>
        public int Closed;
    }

    sealed class Asking(Guest guest)
    {
        public Guest Guest => guest;
        public TaskCompletionSource<bool> Answer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Connections;
    }

    /// <summary>Connecting without having heard the other side: less and less often while it does not answer.</summary>
    sealed class DirectDial
    {
        public const int FirstPause = 5000, LongestPause = 60_000;
        public bool Busy;
        public long Next;
        public int Pause = FirstPause;
    }

    readonly NodeOptions options;
    readonly Guid session = Guid.NewGuid();
    readonly Lock gate = new();
    readonly Discovery discovery;
    readonly Socket listener;
    readonly int tcpPort;
    readonly CancellationTokenSource stop = new();

    readonly Dictionary<Guid, Seen> invites = [];
    readonly Dictionary<Guid, PeerLink> links = [];
    /// <summary>Where each device was when it was last connected, also through another one.</summary>
    readonly Dictionary<Guid, Place> lastAt = [];
    readonly Dictionary<(Guid Device, Place At), DirectDial> direct = [];
    readonly Dictionary<Guid, Asking> guests = [];
    readonly HashSet<Guid> dialing = [];
    readonly byte[] secret, publicKey;
    readonly HashSet<IPEndPoint> knocking = [];
    readonly Dictionary<IPEndPoint, long> answered = [];
    readonly List<Clip> history = [];
    IReadOnlyList<NearbyRoom> lastNearby = [];
    string name;
    IPEndPoint? manual;
    Membership? membership;
    Room? room => membership?.Room;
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
    /// <summary><see cref="Membership"/> changed: save it.</summary>
    public event Action? MembershipChanged;
    /// <summary><see cref="Places"/> changed: save them.</summary>
    public event Action? PlacesChanged;
    /// <summary>Someone with the right code wants to come in: ask, then call <see cref="Answer"/>.</summary>
    public event Action<Guest>? GuestArrived;
    /// <summary>Another member removed this device from the room.</summary>
    public event Action<Room>? Evicted;

    public ClipNode(NodeOptions options)
    {
        this.options = options;
        Log = options.Log ?? new ConnectionLog();
        name = options.DeviceName;
        (secret, publicKey) = options is { Secret: { } s, PublicKey: { } p } ? (s, p) : Primitives.NewIdentity();
        listener = Listen(options);
        tcpPort = ((IPEndPoint)listener.LocalEndPoint!).Port;
        try { discovery = new Discovery(options.Bind, options.UdpPort, options.Broadcast); }
        catch { listener.Dispose(); throw; }
        discovery.Received += OnPacket;
        discovery.OtherVersion += () =>
        {
            var before = OtherVersionNearby;
            Volatile.Write(ref otherVersionAt, Environment.TickCount64);
            if (!before) Raise(Changed);
        };
    }

    public ConnectionLog Log { get; }

    /// <summary>
    /// What the app does with the news must not end what brought it: these loops and connections run as long as the app.
    /// </summary>
    void Raise(Action? listeners)
    {
        foreach (var one in Delegate.EnumerateInvocationList(listeners))
            try { one(); }
            catch (Exception e) { Log.Add($"앱 오류: {e.GetType().Name} {e.Message}", "app"); }
    }

    void Raise<T>(Action<T>? listeners, T with)
    {
        foreach (var one in Delegate.EnumerateInvocationList(listeners)) Raise(() => one(with));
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

    public Guid DeviceId => options.DeviceId;
    public int UdpPort => discovery.Port;
    public int TcpPort => tcpPort;
    public static string? LocalAddress => Discovery.LocalAddress();

    public Room? Room { get { lock (gate) return room; } }
    public Membership? Membership { get { lock (gate) return membership; } }

    public IReadOnlyList<Guest> Guests { get { lock (gate) return [.. guests.Values.Select(g => g.Guest)]; } }
    /// <summary>The code was right and the other device is asking its user.</summary>
    public bool WaitingForAnswer { get { lock (gate) return attempt?.Waiting > 0; } }

    /// <summary>The invite this device shows at the moment, if it is still open.</summary>
    public Invite? Invite { get { lock (gate) return OpenInvite(); } }

    /// <summary>The same for a QR code.</summary>
    public Ticket? Ticket => Invite is { } open
        ? new Ticket(open.Id, open.Code, IPAddress.TryParse(LocalAddress, out var ip) ? ip : null, tcpPort, UdpPort) : null;

    public IReadOnlyList<Member> Members
    {
        get { lock (gate) return [.. links.Values.Select(l => new Member(l.Peer.Device, l.Peer.Name, l.Peer.Platform)).OrderBy(m => m.Name, StringComparer.CurrentCulture)]; }
    }

    /// <summary>The other devices of the room, connected ones first.</summary>
    public IReadOnlyList<RoomDevice> Devices
    {
        get
        {
            lock (gate) return [.. (membership?.Known ?? []).Select(k => new RoomDevice(k.Id, k.Name, k.Platform, links.TryGetValue(k.Id, out var l), l?.Peer.Files == true, l?.Via is not null))
                .OrderByDescending(d => d.Connected).ThenBy(d => d.Name, StringComparer.CurrentCulture)];
        }
    }

    public IReadOnlyList<NearbyRoom> NearbyRooms { get { lock (gate) return Nearby(); } }
    /// <summary>A device nearby runs an older or newer ClipRoom; the two cannot see each other's rooms.</summary>
    public bool OtherVersionNearby => Environment.TickCount64 - Volatile.Read(ref otherVersionAt) < SightingLife.TotalMilliseconds;
    long otherVersionAt = long.MinValue / 2;
    bool otherVersionShown;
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

    /// <summary>Enter a room whose key is known: one just created or just joined.</summary>
    public void Enter(Room next) => Enter(Core.Membership.Of(next));

    /// <summary>The same for the room saved last time.</summary>
    /// <param name="places">Where the others were last.</param>
    public void Enter(Membership saved, IEnumerable<PeerAddress>? places = null)
    {
        Leave();
        lock (gate)
        {
            membership = saved;
            foreach (var (device, at) in Read(places ?? [])) lastAt[device] = at;
        }
        Log.Add($"방에 있음: {saved.Room.Name}, 이 기기 {name} ({LocalAddress ?? "주소 없음"}), 아는 기기 {saved.Known.Count}대");
        Hurry();
        Raise(MembershipChanged);
        Raise(Changed);
    }

    /// <summary>Where each other device was when it was last connected.</summary>
    public IReadOnlyList<PeerAddress> Places
    {
        get { lock (gate) return [.. lastAt.Where(m => membership?.Find(m.Key) is not null).Select(m => new PeerAddress(m.Key, m.Value.Ip.ToString(), m.Value.Udp, m.Value.Tcp))]; }
    }

    static Dictionary<Guid, Place> Read(IEnumerable<PeerAddress> places)
    {
        var read = new Dictionary<Guid, Place>();
        foreach (var p in places.Take(Core.Membership.MaxKnown))
            if (p is not null && IPAddress.TryParse(p.Ip, out var ip) && ip.AddressFamily == AddressFamily.InterNetwork)
                read[p.Device] = Place.Of(ip, p.Udp, p.Tcp);
        return read;
    }

    /// <summary>
    /// Takes a device out of the room. The others get a new key, at once or when they are back; the removed one is told
    /// to leave, and if it does not, its key opens nothing any more. Open invites end, as it may know the code.
    /// </summary>
    public void Remove(Guid device)
    {
        List<PeerLink> open;
        MoveMessage move;
        lock (gate)
        {
            if (membership?.Find(device) is not { } target) return;
            membership = membership.Without(target);
            move = membership.Describe(new KnownDevice(options.DeviceId, name, options.Platform, publicKey));
            open = Detach();
        }
        var body = JsonSerializer.SerializeToUtf8Bytes(move, Json.Default.MoveMessage);
        foreach (var link in open)
            _ = link.Peer.Device == device ? link.FinishAsync(FrameType.Removed) : link.FinishAsync(FrameType.Move, body);
        MovedOn();
    }

    /// <summary>Everything that belongs to the key used so far ends. Call it locked; the caller closes the links.</summary>
    List<PeerLink> Detach()
    {
        List<PeerLink> open = [.. links.Values];
        invite = null;
        foreach (var asking in guests.Values) asking.Answer.TrySetResult(false);
        guests.Clear();
        links.Clear();
        dialing.Clear();
        relaying.Clear();
        apartSince.Clear();
        roomStop.Cancel();
        roomStop = new CancellationTokenSource();
        return open;
    }

    void MovedOn()
    {
        Hurry();
        Raise(MembershipChanged);
        Raise(Changed);
    }

    void OnMoved(PeerLink link, MoveMessage move)
    {
        List<PeerLink> open;
        lock (gate)
        {
            if (!IsCurrent(link) || membership!.MoveTo(move, new KnownDevice(options.DeviceId, name, options.Platform, publicKey)) is not { } next) return;
            membership = next;
            open = Detach();
        }
        foreach (var old in open) old.Dispose();
        MovedOn();
    }

    void OnRemoved(PeerLink link)
    {
        Room left;
        lock (gate)
        {
            if (!IsCurrent(link)) return;
            left = room!;
        }
        Leave();
        Raise(Evicted, left);
    }

    void OnPeerLeft(PeerLink link)
    {
        lock (gate)
        {
            if (!IsCurrent(link)) return;
            membership = membership!.Forget(link.Peer.Device);
        }
        Raise(MembershipChanged);
    }

    bool IsCurrent(PeerLink link) => links.TryGetValue(link.Peer.Device, out var known) && known == link;

    /// <summary>Let a waiting guest in, or not. A refusal also ends the invite: someone has the code who should not.</summary>
    public void Answer(Guid guest, bool allow)
    {
        lock (gate)
        {
            if (!guests.Remove(guest, out var asking)) return;
            asking.Answer.TrySetResult(allow);
            if (!allow) invite = null;
        }
        Raise(Changed);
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
        Raise(Changed);
        return made;
    }

    public void EndInvite()
    {
        lock (gate) invite = null;
        Raise(Changed);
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
        var mine = new Attempt(target, key);
        lock (gate) attempt = mine;
        var until = Environment.TickCount64 + (long)(timeout ?? TimeSpan.FromSeconds(12)).TotalMilliseconds;
        IPEndPoint? host = null;
        var hostPort = 0;
        while (!mine.Done.Task.IsCompleted && (Volatile.Read(ref mine.Waiting) > 0 || Environment.TickCount64 < until))
        {
            if (Volatile.Read(ref mine.Waiting) > 0)
            {
                // One connection is enough now. If it breaks, there is some time left to try again.
                until = Math.Max(until, Environment.TickCount64 + 5000);
                await Task.WhenAny(mine.Done.Task, Task.Delay(500));
                continue;
            }
            Seen? seen;
            lock (gate) invites.TryGetValue(target, out seen);
            if (seen is null && ticket?.Host is { } ip)
                seen = new Seen(new NearbyRoom(target, "", ""), ticket.TcpPort, new IPEndPoint(ip, ticket.UdpPort), 0);
            if (seen is not null)
            {
                (host, hostPort) = (seen.From, seen.Port);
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
            Packet here;
            CancellationToken ct;
            lock (gate) (here, ct) = (Here(joined), roomStop.Token);
            if (host is not null)
            {
                discovery.SendTo(here, host);
                // And without waiting for an answer to that, as for a member that is missing. Its id is not known yet.
                _ = Task.Run(() => DialDirect(default, Place.Of(host.Address, host.Port, hostPort), new DirectDial(), joined, ct));
            }
        }
        return (result, joined);
    }

    /// <param name="forGood">False when only the app closes: the others keep this device on their list.</param>
    public void Leave(bool forGood = true)
    {
        List<PeerLink> open;
        Room left;
        lock (gate)
        {
            if (room is null) return;
            left = room;
            membership = null;
            lastAt.Clear();
            current = null;
            history.Clear();
            open = Detach();
        }
        foreach (var link in open) _ = link.FinishAsync(forGood ? FrameType.Left : FrameType.Bye);
        discovery.Broadcast(Packet.Seal(left, new MemberBeacon(options.DeviceId, tcpPort, Bye: true)));
        if (forGood) Raise(MembershipChanged);
        Raise(Changed);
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
    /// <param name="taken">A picture that was just taken: it is new, however much it looks like the one before (two pages of a document do).</param>
    public bool Publish(ClipContent content, DateTimeOffset? copiedAt = null, bool taken = false)
    {
        if (content.Data.Length is 0 or > ClipContent.MaxBytes) return false;
        // How a new photo looks matters only for what comes after it: it goes out first.
        if (!taken) content.Warm();
        Clip clip;
        PeerLink[] to;
        lock (gate)
        {
            if (room is null) return false;
            // The same thing again, or the echo of a clip that was just put on this clipboard.
            if (current is not null && (taken ? current.Content.Equal(content) : current.Content.SameAs(content))) return false;
            var now = DateTimeOffset.Now;
            var last = current?.Stamp.Time ?? 0;
            if (copiedAt is { } at && at.ToUnixTimeMilliseconds() <= last) return false;
            var time = Math.Max((copiedAt is { } a && a < now ? a : now).ToUnixTimeMilliseconds(), last + 1);
            clip = new Clip(new ClipStamp(time, options.DeviceId), name, content, now);
            Remember(clip, taken);
            to = [.. links.Values];
        }
        foreach (var link in to) link.Send(clip, keep: taken);
        if (taken) _ = Task.Run(content.Warm);
        Raise(Changed);
        return true;
    }

    void OnClip(PeerLink link, Clip clip)
    {
        clip.Content.Warm();
        lock (gate)
        {
            if (!IsCurrent(link)) return;
            if (current is not null && clip.Stamp.CompareTo(current.Stamp) <= 0) return;
            // A device of an older version sends back a picture its clipboard saved anew: nothing new.
            // Two that look alike from one device are two pictures: that device has looked already.
            if (current is not null && clip.Content.Kind == ClipKind.Image && Repeats(clip, current)) return;
            Remember(clip);
        }
        Raise(ClipReceived, clip);
        Raise(Changed);
    }

    static bool Repeats(Clip clip, Clip before) =>
        clip.Stamp.Origin == before.Stamp.Origin ? clip.Content.Equal(before.Content) : clip.Content.SameAs(before.Content);

    void Remember(Clip clip, bool taken = false)
    {
        current = clip;
        history.RemoveAll(c => taken ? clip.Content.Equal(c.Content) : Repeats(clip, c));
        history.Insert(0, clip);
        if (history.Count > HistorySize) history.RemoveAt(HistorySize);
    }

    // ---- Finding each other ----

    /// <summary>Call it locked.</summary>
    Packet Here(Room to) => Packet.Seal(to, options.NoRelay ? new MemberBeacon(options.DeviceId, tcpPort)
        : new MemberBeacon(options.DeviceId, tcpPort, Session: session, With: MemberBeacon.Name(links.Values.Where(l => l.Via is null).Select(l => l.Peer.Device))));

    /// <summary>Is there a connection to it that does not go through another device?</summary>
    bool Direct(Guid device) => links.TryGetValue(device, out var link) && link.Via is null;

    /// <summary>Tell the network about us now: at start, on a network change, on wake-up.</summary>
    public void Announce()
    {
        List<Packet> packets = [];
        IPEndPoint? extra;
        (Guid Device, Place At)[] missing;
        TimeSpan? sweepEvery;
        lock (gate)
        {
            if (room is null) packets.Add(new Packet(Packet.AppId, "query"));
            else packets.Add(Here(room));
            if (Invitation() is { } open) packets.Add(open);
            extra = manual;
            missing = Missing();
            sweepEvery = SweepEvery();
        }
        foreach (var packet in packets)
        {
            discovery.Broadcast(packet);
            if (extra is not null) discovery.SendTo(packet, extra);
        }
        Reach(missing, packets[0]);
        ReachThroughOthers();
        var now = Environment.TickCount64;
        if (sweepEvery is { } every && now - Volatile.Read(ref sweptAt) >= every.TotalMilliseconds && Interlocked.Exchange(ref sweeping, 1) == 0)
        {
            Volatile.Write(ref sweptAt, now);
            _ = Task.Run(() =>
            {
                try { discovery.SendToNeighbours(packets, stop.Token); }
                finally { Volatile.Write(ref sweeping, 0); }
            });
        }
    }

    /// <summary>
    /// Where members that are not connected should be: where they were last, and where the connected ones say they are.
    /// Two phones on a Wi-Fi that drops broadcasts find each other only this way. Call it locked.
    /// </summary>
    (Guid Device, Place At)[] Missing()
    {
        if (membership is null) return [];
        var last = lastAt.Where(m => membership.Find(m.Key) is not null);
        return [.. last.Concat(links.Values.SelectMany(l => l.Told))
            .Where(m => m.Key != options.DeviceId && !Direct(m.Key)).Select(m => (m.Key, m.Value)).Distinct()];
    }

    /// <summary>
    /// Announces to them, whose answer makes both sides connect, and also connects straight away: some Wi-Fi
    /// passes connections between two of its devices, but not these packets.
    /// </summary>
    void Reach((Guid Device, Place At)[] missing, Packet here)
    {
        foreach (var at in missing.Select(m => m.At).Distinct()) discovery.SendTo(here, new IPEndPoint(at.Ip, at.Udp));
        List<((Guid Device, Place At) To, DirectDial Dial)> due = [];
        Room target;
        CancellationToken ct;
        lock (gate)
        {
            foreach (var gone in direct.Keys.Except(missing).ToArray()) direct.Remove(gone);
            if (room is null) return;
            (target, ct) = (room, roomStop.Token);
            foreach (var to in missing)
            {
                if (!direct.TryGetValue(to, out var dial)) direct[to] = dial = new DirectDial();
                if (dial.Busy || Environment.TickCount64 < dial.Next) continue;
                dial.Busy = true;
                due.Add((to, dial));
            }
        }
        foreach (var (to, dial) in due) _ = Task.Run(() => DialDirect(to.Device, to.At, dial, target, ct));
    }

    async Task DialDirect(Guid device, Place at, DirectDial dial, Room target, CancellationToken ct)
    {
        try
        {
            // The packets go first, and then the smaller id, so that normally only one connection is made.
            await Task.Delay(options.DeviceId.CompareTo(device) > 0 ? 2300 : 1500, ct);
            lock (gate)
            {
                if (links.TryGetValue(device, out var link) && (link.Via is null || link.Busy)) return;
                // The router gave the address to a device that is connected: dialing it would only replace that connection.
                if (links.Values.Any(l => at.Equals(l.Place))) return;
            }
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            // Long enough for a few tries of the system, as a sleeping phone may miss the first.
            limit.CancelAfter(10_000);
            await Connect(await ConnectTo(new IPEndPoint(at.Ip, at.Tcp), limit.Token), [target], dialed: true, ct);
        }
        // Tried again after a pause.
        catch (Exception e) when (!ct.IsCancellationRequested) { Log.Add($"{NameOf(device)}에 직접 연결 안 됨, {at.Ip}:{at.Tcp}: {ConnectionLog.Explain(e)}", $"dial {device} {at.Ip}"); }
        catch { /* the room is over */ }
        finally
        {
            lock (gate)
            {
                dial.Busy = false;
                dial.Next = Environment.TickCount64 + dial.Pause;
                dial.Pause = Math.Min(dial.Pause * 2, DirectDial.LongestPause);
            }
        }
    }

    string NameOf(Guid device) { lock (gate) return membership?.Find(device)?.Name ?? $"새 기기 {device.ToString()[..4]}"; }

    /// <summary>Tells every connected device where the others are. Call it locked, so that the last list is the newest.</summary>
    void TellPeers()
    {
        foreach (var link in links.Values)
            link.Tell(new PeersMessage([.. links.Values.Where(l => l != link && l.Place is not null)
                .Select(l => new PeerAddress(l.Peer.Device, l.Place!.Ip.ToString(), l.Place.Udp, l.Place.Tcp, l.Peer.Relay))]));
    }

    void OnPeersTold(PeerLink link, PeersMessage told)
    {
        Packet here;
        (Guid Device, Place At)[] missing;
        PeerLink[] lost;
        lock (gate)
        {
            if (!IsCurrent(link)) return;
            link.Told = Read(told.Peers);
            link.Carries = link.Via is null && link.Peer.Relay ? told.Peers.Where(p => p is { Relay: true }).Select(p => p.Device).ToHashSet() : [];
            // It has lost the other end, and with that the connection it carried.
            lost = [.. links.Values.Where(l => l.Via == link && !link.Carries.Contains(l.Peer.Device))];
            missing = Missing();
            here = Here(room!);
        }
        foreach (var l in lost) l.Close($"{link.Peer.Name}이(가) 그 기기와 끊김");
        // Now, and from here on with every announcement.
        Reach(missing, here);
        ReachThroughOthers();
    }

    // ---- Through another device ----

    /// <summary>Connections that others carry for this device, or are asked to.</summary>
    readonly Dictionary<(Guid Peer, ulong Number), RelayStream> relays = [];
    /// <summary>Devices a relay is being opened to, and when the next try is due.</summary>
    readonly Dictionary<Guid, long> relaying = [];
    /// <summary>Since when a device is known to be there but not connected.</summary>
    readonly Dictionary<Guid, long> apartSince = [];
    const int MostRelays = 64;

    /// <summary>
    /// Some Wi-Fi passes nothing at all between two of its devices, while both reach a third. When trying directly has
    /// not worked for a while, that one carries the connection; trying goes on, and a direct one takes over.
    /// </summary>
    void ReachThroughOthers()
    {
        if (options.NoRelay) return;
        List<(Guid Device, PeerLink Via)> due = [];
        Room target;
        CancellationToken ct;
        lock (gate)
        {
            if (room is null) return;
            (target, ct) = (room, roomStop.Token);
            var now = Environment.TickCount64;
            // A computer rather than a phone: it stays on.
            var ways = links.Values.Where(l => l.Via is null).OrderBy(l => l.Peer.Platform == "android")
                .SelectMany(l => l.Carries.Select(d => (Device: d, Via: l))).Where(w => w.Device != options.DeviceId && !links.ContainsKey(w.Device)).DistinctBy(w => w.Device).ToArray();
            foreach (var met in apartSince.Keys.Except(ways.Select(w => w.Device)).ToArray()) { apartSince.Remove(met); relaying.Remove(met); }
            foreach (var way in ways)
            {
                if (apartSince.TryAdd(way.Device, now) || now - apartSince[way.Device] < options.RelayAfter.TotalMilliseconds) continue;
                // The smaller id asks; both see the same, so one is enough.
                if (options.DeviceId.CompareTo(way.Device) > 0 || relaying.TryGetValue(way.Device, out var next) && now < next) continue;
                relaying[way.Device] = now + 15_000;
                due.Add(way);
            }
        }
        foreach (var (device, via) in due)
            _ = Task.Run(async () =>
            {
                try
                {
                    using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    limit.CancelAfter(8000);
                    var stream = Relay(via, device, BitConverter.ToUInt64(Guid.NewGuid().ToByteArray(), 8)) ?? throw new IOException();
                    try { await stream.Begin(limit.Token); } catch { stream.Dispose(); throw; }
                    await Connect(stream, [target], dialed: true, ct);
                }
                catch (Exception e) when (!ct.IsCancellationRequested) { Log.Add($"{NameOf(device)}에 {via.Peer.Name}을(를) 거쳐 연결 안 됨: {ConnectionLog.Explain(e)}", $"relay {device}"); }
                catch { /* the room is over */ }
            });
    }

    RelayStream? Relay(PeerLink via, Guid peer, ulong number)
    {
        var stream = new RelayStream(via, peer, number, s => { lock (gate) relays.Remove((s.Peer, s.Number)); });
        lock (gate) return relays.Count < MostRelays && IsCurrent(via) && relays.TryAdd((peer, number), stream) ? stream : null;
    }

    void OnRelayed(PeerLink link, byte type, ReadOnlyMemory<byte> body)
    {
        if (options.NoRelay || body.Length < RelayStream.HeadSize) return;
        var (other, number, what) = RelayStream.Head(body.Span);
        var data = body[RelayStream.HeadSize..];
        if (type == FrameType.RelayTo)
        {
            // Carried on to the other device, which reads there who it is from.
            PeerLink? to;
            lock (gate) if (!IsCurrent(link) || !links.TryGetValue(other, out to) || to.Via is not null || !to.Peer.Relay) to = null;
            if (to?.Soon(FrameType.RelayFrom, RelayStream.Frame(link.Peer.Device, number, what, data.Span)) != true && what != RelayStream.End)
                link.Soon(FrameType.RelayFrom, RelayStream.Frame(other, number, RelayStream.End));
            return;
        }
        RelayStream? stream;
        Room[] accepted;
        CancellationToken ct;
        lock (gate)
        {
            relays.TryGetValue((other, number), out stream);
            if (stream is not null && stream.Via != link) return;
            (accepted, ct) = (membership is null ? [] : [membership.Room, .. membership.Past], roomStop.Token);
        }
        if (stream is not null) { stream.Arrived(what, data.ToArray()); return; }
        if (what != RelayStream.Opens || accepted.Length == 0 || Relay(link, other, number) is not { } opened)
        {
            if (what != RelayStream.End) link.Soon(FrameType.RelayTo, RelayStream.Frame(other, number, RelayStream.End));
            return;
        }
        _ = Task.Run(async () => { try { await Connect(opened, accepted, dialed: false, ct); } catch { /* it asks again */ } });
    }

    long sweptAt = long.MinValue / 2;
    int sweeping;
    /// <summary>Sweep often until then. A sweep is hundreds of packets, so a computer left alone does it rarely.</summary>
    long eagerUntil = Environment.TickCount64 + EagerTime;
    const int EagerTime = 2 * 60 * 1000;

    /// <summary>How often to sweep now; null while nobody is missing.</summary>
    TimeSpan? SweepEvery()
    {
        if (!options.Sweep) return null;
        var eager = Environment.TickCount64 < Volatile.Read(ref eagerUntil);
        if (options.SweepSparingly)
        {
            if (!eager) return null;
            if (room is null || attempt is not null) return TimeSpan.FromSeconds(20);
            return membership!.Known.Any(k => k.Id != options.DeviceId && !links.ContainsKey(k.Id)) ? TimeSpan.FromMinutes(1) : null;
        }
        var open = OpenInvite();
        // Somebody is joining, or is about to: a code that runs out was made just now.
        if (attempt is not null || open is { Standing: false } || (room is null && invites.Count > 0)) return TimeSpan.FromSeconds(4);
        // Less than SightingLife, or a room that stays open would come and go on the screens of others.
        if (open is not null) return TimeSpan.FromSeconds(eager ? 4 : 25);
        if (room is null) return TimeSpan.FromSeconds(eager ? 4 : 60);
        return membership!.Known.Any(k => k.Id != options.DeviceId && !links.ContainsKey(k.Id)) ? TimeSpan.FromSeconds(eager ? 20 : 60) : null;
    }

    Packet? Invitation() => room is not null && OpenInvite() is { } open
        ? new Packet(Packet.AppId, "invite", open.Id, room.Name, tcpPort, open.Standing, name) : null;

    void Knock(Guid on, IPEndPoint host) => discovery.SendTo(new Packet(Packet.AppId, "knock", on, Port: tcpPort), host);

    /// <summary>Makes every connection anew.</summary>
    public void Reconnect()
    {
        PeerLink[] open;
        lock (gate) open = [.. links.Values];
        foreach (var link in open) link.Close("새로 연결하려고 닫음");
        Hurry();
    }

    /// <summary>
    /// The device is on another network, or on one more, or on one less. What ran over an address it no longer has is
    /// dead even if it does not know it yet; the rest may be as good as before, so it is only asked.
    /// </summary>
    /// <param name="what">What happened, for the log.</param>
    public void NetworkChanged(string what)
    {
        Log.Add($"네트워크 바뀜: {what}, 이 기기 {LocalAddress ?? "주소 없음"}");
        var mine = Discovery.OwnAddresses();
        PeerLink[] open;
        lock (gate) open = [.. links.Values.Where(l => l.Via is null)];
        foreach (var link in open)
            if (mine.Count > 0 && link.Local is { } local && !mine.Contains(local)) link.Close($"이 기기에 {local} 주소가 더는 없음");
            else link.Probe("네트워크 바뀜");
        Hurry();
    }

    /// <summary>The device was woken: connections may have died while it slept.</summary>
    public void Woke()
    {
        PeerLink[] open;
        lock (gate) open = [.. links.Values];
        foreach (var link in open) link.Probe("기기가 깨어남");
        Hurry();
    }

    /// <summary>Something changed: announce now, and again a few times soon, as single packets get lost on Wi-Fi.</summary>
    public void Hurry()
    {
        Volatile.Write(ref hurryUntil, Environment.TickCount64 + 3000);
        Volatile.Write(ref eagerUntil, Environment.TickCount64 + EagerTime);
        if (!options.SweepSparingly) Volatile.Write(ref sweptAt, long.MinValue / 2);
        lock (gate) foreach (var dial in direct.Values) (dial.Next, dial.Pause) = (0, DirectDial.FirstPause);
        lock (hurry) if (hurry.CurrentCount == 0) hurry.Release();
    }

    async Task BeaconLoop()
    {
        while (!stop.IsCancellationRequested)
        {
            // A device that stops announcing itself is not found again, so nothing may end this loop.
            try { Announce(); } catch (Exception e) when (!stop.IsCancellationRequested) { Log.Add($"알림 오류: {e.GetType().Name} {e.Message}", "announce"); }
            bool changed;
            lock (gate)
            {
                var now = Environment.TickCount64;
                foreach (var (id, s) in invites.ToArray())
                    if (now - s.At > SightingLife.TotalMilliseconds) invites.Remove(id);
                foreach (var (to, at) in answered.ToArray())
                    if (now - at > 5000) answered.Remove(to);
                changed = NearbyChanged();
                if (otherVersionShown != OtherVersionNearby) { otherVersionShown = !otherVersionShown; changed = true; }
                if (invite is { IsOver: true }) { invite = null; changed = true; }
            }
            if (changed) Raise(Changed);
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
        if (options.Loses?.Invoke(from) == true) return;
        var changed = false;
        Packet? reply = null;
        MemberBeacon? member = null;
        Room? with = null;
        Guid? knock = null;
        Invite? asked = null;
        PeerLink? doubtful = null;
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
                case "room" when membership is not null:
                    // An old key: a device that was off when the room moved on, or one that was removed.
                    with = membership.Past.Prepend(membership.Room).FirstOrDefault(r => (member = packet.Open(r)) is not null);
                    if (with is null || member is null || member.Device == options.DeviceId || member.Bye || member.Port is < 1 or > 65535) { member = null; break; }
                    if (links.TryGetValue(member.Device, out var link) && link.Via is null)
                    {
                        // It was started anew, or lost the connection that this side still has. Only a hint, as a packet can be
                        // an old one sent again, and only with the key of today, as a removed device still has the one before.
                        var anew = member.Session != default && member.Session != link.Peer.Session;
                        var lost = member.With is not null && !member.Names(options.DeviceId) && Environment.TickCount64 - link.OpenedAt > 3000;
                        if (with != membership.Room || !anew && !lost) { member = null; break; }
                        doubtful = link;
                    }
                    // Answer straight back. A firewall that blocks strangers still lets in the reply to its
                    // own broadcast, so this is how a device behind one gets found.
                    if (MayAnswer(from)) reply = Here(with);
                    break;
            }
        }
        if (reply is not null) discovery.SendTo(reply, from);
        if (knock is { } on) Knock(on, from);
        if (asked is not null) DialNewcomer(asked, new IPEndPoint(from.Address, packet.Port));
        doubtful?.Probe("상대는 이 연결을 모름");
        if (member is not null) Dial(member, with!, from);
        if (changed) Raise(Changed);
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
            int closed;
            do
            {
                closed = Volatile.Read(ref mine.Closed);
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                limit.CancelAfter(5000);
                using var socket = await ConnectTo(new IPEndPoint(host.From.Address, host.Port), limit.Token);
                await AskIn(socket, mine, dialed: true, limit);
            }
            while (Volatile.Read(ref mine.Closed) > closed && !mine.Done.Task.IsCompleted);
        }
        catch { /* tried again until the time is up */ }
    }

    async Task AskIn(Socket socket, Attempt mine, bool dialed, CancellationTokenSource limit)
    {
        if (mine.Done.Task.IsCompleted || Volatile.Read(ref mine.Waiting) > 0) return;
        var ct = limit.Token;
        using var channel = await SecureChannel.OpenInviteAsync(socket, mine.Key, dialed, ct);
        string myName;
        lock (gate) myName = name;
        await channel.SendAsync(FrameType.Knock, JsonSerializer.SerializeToUtf8Bytes(new KnockMessage(options.DeviceId, myName, options.Platform), Json.Default.KnockMessage), ct);
        var waiting = false;
        try
        {
            while (true)
            {
                var (type, body) = await channel.ReceiveAsync(ct);
                switch (type)
                {
                    case FrameType.Wait when !waiting:
                        waiting = true;
                        Interlocked.Increment(ref mine.Waiting);
                        limit.CancelAfter(AnswerTime + TimeSpan.FromSeconds(5));
                        Raise(Changed);
                        break;
                    case FrameType.Welcome when JsonSerializer.Deserialize(body.Span, Json.Default.WelcomeMessage) is { } welcome:
                        mine.Done.TrySetResult((JoinResult.Joined, new Room(welcome.Name, welcome.Key, welcome.Epoch)));
                        return;
                    case FrameType.Refused:
                        mine.Done.TrySetResult((body.Length > 0 ? JoinResult.NoAnswer : JoinResult.Refused, null));
                        return;
                    default: return;
                }
            }
        }
        // The host hangs up without a word when the code is wrong. A network that breaks looks the same, so it counts
        // only the second time, and not while the host is asking its user on another connection.
        catch (Exception e) when (!waiting && e is WrongKeyException or EndOfStreamException or IOException { InnerException: SocketException { SocketErrorCode: SocketError.ConnectionReset } })
        {
            if (Interlocked.Increment(ref mine.Closed) >= 2 && Volatile.Read(ref mine.Waiting) == 0) mine.Done.TrySetResult((JoinResult.WrongCode, null));
        }
        finally
        {
            if (waiting) { Interlocked.Decrement(ref mine.Waiting); Raise(Changed); }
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
        using var channel = await SecureChannel.OpenInviteAsync(socket, open.Key, dialed, ct);
        // Nothing is sent before the other side has proved the code, so there is nothing to collect here.
        KnockMessage? knock;
        try
        {
            var (type, body) = await channel.ReceiveAsync(ct);
            knock = type == FrameType.Knock ? JsonSerializer.Deserialize(body.Span, Json.Default.KnockMessage) : null;
        }
        catch (WrongKeyException) { open.Failed(); throw; }
        if (knock is null || knock.Device == default) return;

        // The code alone does not open the door: it may have been seen by someone else.
        Asking? asking;
        Room target;
        var isNew = false;
        lock (gate)
        {
            if (OpenInvite() != open || !open.TakesGuests || room is null) return;
            target = room;
            if (!guests.TryGetValue(knock.Device, out asking))
            {
                if (guests.Count >= MaxGuests) return;
                guests[knock.Device] = asking = new Asking(new Guest(knock.Device, Core.Room.CleanName(knock.Name ?? ""), knock.Platform ?? ""));
                isNew = true;
            }
            asking.Connections++;
        }
        if (isNew) { Raise(GuestArrived, asking.Guest); Raise(Changed); }
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
        limit.CancelAfter(AnswerTime + TimeSpan.FromSeconds(10));
        try
        {
            await channel.SendAsync(FrameType.Wait, default, limit.Token);
            // The guest says nothing more, so this ends when it hangs up.
            var gone = channel.ReceiveAsync(limit.Token);
            await Task.WhenAny(asking.Answer.Task, gone, Task.Delay(AnswerTime, limit.Token));
            if (gone.IsCompleted) { _ = gone.Exception; return; }
            if (asking.Answer.Task is { IsCompletedSuccessfully: true, Result: true })
            {
                // Allowed a moment ago, but the room may have moved on since.
                lock (gate) if (room != target) return;
                await channel.SendAsync(FrameType.Welcome, JsonSerializer.SerializeToUtf8Bytes(new WelcomeMessage(target.Name, target.Key, target.Epoch), Json.Default.WelcomeMessage), limit.Token);
            }
            else await channel.SendAsync(FrameType.Refused, asking.Answer.Task.IsCompleted ? default : new byte[1], limit.Token);
            // Let the newcomer read it and hang up first.
            try { await gone.WaitAsync(TimeSpan.FromSeconds(3)); } catch { }
        }
        finally
        {
            lock (gate) if (--asking.Connections == 0 && guests.TryGetValue(knock.Device, out var listed) && listed == asking) guests.Remove(knock.Device);
            Raise(Changed);
        }
    }

    async Task<Socket> ConnectTo(IPEndPoint to, CancellationToken ct)
    {
        if (options.Blocks?.Invoke(to) == true) { await Task.Delay(Timeout.Infinite, ct); }
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        try { await socket.ConnectAsync(to, ct); return socket; }
        catch { socket.Dispose(); throw; }
    }

    // ---- Connections ----

    HelloMessage Me() => new(options.DeviceId, session, name, options.Platform, publicKey, Files: true, Udp: UdpPort, Tcp: tcpPort, Relay: !options.NoRelay);

    /// <summary>
    /// Both sides may dial, since either may be behind a firewall. The smaller id goes first and the
    /// other waits a moment, so normally only one connection is made.
    /// </summary>
    void Dial(MemberBeacon to, Room target, IPEndPoint from)
    {
        CancellationToken ct;
        bool wait;
        lock (gate)
        {
            if (!Uses(target) || Direct(to.Device) || links.TryGetValue(to.Device, out var link) && link.Busy || !dialing.Add(to.Device)) return;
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
                    lock (gate) if (Direct(to.Device)) return;
                }
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
                limit.CancelAfter(4000);
                await Connect(await ConnectTo(new IPEndPoint(from.Address, to.Port), limit.Token), [target], dialed: true, ct);
            }
            // The next beacon tries again.
            catch (Exception e) when (!ct.IsCancellationRequested) { Log.Add($"{NameOf(to.Device)}의 신호는 들리는데 연결 안 됨, {from.Address}:{to.Port}: {ConnectionLog.Explain(e)}", $"dial {to.Device} {from.Address}"); }
            catch { /* the room is over */ }
            finally { lock (gate) if (!ct.IsCancellationRequested) dialing.Remove(to.Device); }
        });
    }

    bool Uses(Room target) => membership is not null && (membership.Room == target || membership.Past.Contains(target));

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
        // Longer than the dialing side waits: hanging up first would look like a refusal.
        limit.CancelAfter(8000);
        var wantsInvite = await SecureChannel.WantsInviteAsync(socket, limit.Token);
        Room[] accepted;
        Invite? open;
        Attempt? mine;
        CancellationToken ct;
        lock (gate) (accepted, open, mine, ct) = (membership is null ? [] : [membership.Room, .. membership.Past], OpenInvite(), attempt, roomStop.Token);
        if (!wantsInvite && accepted.Length > 0) await Connect(socket, accepted, dialed: false, ct);
        else if (wantsInvite && mine is not null) await AskIn(socket, mine, dialed: false, limit);
        else if (wantsInvite && open is { TakesGuests: true }) await LetIn(socket, open, dialed: false, limit.Token);
        else socket.Dispose();
    }

    async Task Connect(Socket socket, IReadOnlyList<Room> keys, bool dialed, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(5000);
        HelloMessage me;
        lock (gate) me = Me();
        await Use(await PeerLink.OpenAsync(socket, keys, me, secret, dialed, options, limit.Token));
    }

    /// <summary>The same over a connection that another device carries.</summary>
    async Task Connect(RelayStream stream, IReadOnlyList<Room> keys, bool dialed, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(8000);
        HelloMessage me;
        lock (gate) me = Me();
        var link = await PeerLink.OpenAsync(stream, keys, me, secret, dialed, options, limit.Token);
        // The carrier says who it is from, but only the signature proves it.
        if (link.Peer.Device != stream.Peer) { link.Close("다른 기기가 답함"); return; }
        await Use(link);
    }

    async Task Use(PeerLink link)
    {
        if (!Register(link)) await HandOver(link);
    }

    /// <summary>It came with an old key. The key of the device itself tells what to do: give it the new one, or send it away.</summary>
    async Task HandOver(PeerLink link)
    {
        byte type;
        byte[]? body = null;
        lock (gate)
        {
            if (membership is null || !membership.Past.Contains(link.Room)) type = 0;
            else if (membership.Known.Any(k => k.Is(link.Peer)))
            {
                type = FrameType.Move;
                body = JsonSerializer.SerializeToUtf8Bytes(membership.Describe(new KnownDevice(options.DeviceId, name, options.Platform, publicKey)), Json.Default.MoveMessage);
            }
            else type = membership.Removed.Any(k => k.Is(link.Peer)) ? FrameType.Removed : (byte)0;
        }
        if (type == 0) { link.Dispose(); return; }
        link.Start();
        await link.FinishAsync(type, body);
    }

    /// <summary>False when the connection was not opened with the current key.</summary>
    /// <summary>For tests: how many connections were taken into use, so that one dropped and made again shows.</summary>
    internal int LinksMade { get; private set; }

    bool Register(PeerLink link)
    {
        PeerLink? old;
        Clip? latest;
        bool news, moved = false;
        List<PeerLink> orphans = [];
        lock (gate)
        {
            if (room != link.Room) return false;
            if (link.Peer.Device == options.DeviceId || membership!.Meet(link.Peer) is not { } met) { link.Dispose(); return true; }
            links.TryGetValue(link.Peer.Device, out old);
            if (old is not null && !Replaces(link, old))
            {
                link.Close("이미 연결이 있음");
                // Then why does the other side want one more?
                if (link.Via is not null && old.Via is null) old.Probe("다른 기기를 거쳐 연결하려고 함");
                return true;
            }
            news = met != membership;
            membership = met;
            links[link.Peer.Device] = link;
            LinksMade++;
            // Through another device: where that one says it is, for when it is off and the two are on their own.
            if ((link.Place ?? link.Via?.Told.GetValueOrDefault(link.Peer.Device)) is { } at)
            {
                moved = !at.Equals(lastAt.GetValueOrDefault(link.Peer.Device));
                lastAt[link.Peer.Device] = at;
            }
            foreach (var l in links.Values.Where(l => l.Via == old && old is not null)) orphans.Add(l);
            link.ClipArrived += OnClip;
            link.Closed += OnClosed;
            link.Moved += OnMoved;
            link.Removed += OnRemoved;
            link.PeerLeft += OnPeerLeft;
            link.PeersTold += OnPeersTold;
            link.Relayed += OnRelayed;
            link.IncomingFiles = OnIncomingFiles;
            link.SaveFile = (t, path, size) => (FileSaver ?? throw new IOException("No folder.")).Create(t.Id, path, size);
            latest = current;
            TellPeers();
        }
        old?.Close("새 연결로 바뀜");
        foreach (var l in orphans) l.Close("거쳐 온 연결이 바뀜");
        Log.Add(link.Via is { } via ? $"연결됨: {link.Peer.Name}, {via.Peer.Name}을(를) 거쳐서 (서로 직접 닿지 않음)"
            : $"연결됨: {link.Peer.Name}, {link.Place!.Ip} ({(link.Dialed ? "이 기기가 걸음" : "상대가 걺")})");
        if (moved) Raise(PlacesChanged);
        link.Start();
        // Bring the other side up to date; it ignores this if it has something newer.
        if (latest is not null) link.Send(latest);
        if (news) Raise(MembershipChanged);
        Raise(Changed);
        return true;
    }

    /// <summary>
    /// Two connections to one device: both ends must keep the same one. When they were opened together
    /// that is the one dialed by the smaller id; otherwise the new one, as the old one died unnoticed.
    /// </summary>
    bool Replaces(PeerLink link, PeerLink old)
    {
        // A direct one is better than one that somebody has to carry, but not worth breaking off a transfer.
        if (old.Via is null != link.Via is null) return link.Via is null ? !old.Busy : old.Peer.Session != link.Peer.Session;
        if (old.Peer.Session != link.Peer.Session || link.OpenedAt - old.OpenedAt > 8000) return true;
        var iAmSmaller = options.DeviceId.CompareTo(link.Peer.Device) < 0;
        return link.Dialed == iAmSmaller;
    }

    // ---- Files ----

    const int KeptTransfers = 20;
    readonly List<Transfer> transfers = [];
    long transfersShownAt;

    /// <summary>Where received files go. Without one, this device refuses files.</summary>
    public IFileSaver? FileSaver { get; set; }

    /// <summary>Newest first, running ones included.</summary>
    public IReadOnlyList<Transfer> Transfers { get { lock (transfers) return [.. transfers]; } }

    /// <summary>Progress, a few times a second at most, and every end.</summary>
    public event Action? TransfersChanged;
    public event Action<Transfer>? TransferEnded;

    /// <summary>Null when that device is not connected, or too old for files.</summary>
    public Transfer? SendFiles(Guid device, IReadOnlyList<OutgoingFile> files, string? name = null)
    {
        if (files.Count == 0) return null;
        PeerLink? link;
        lock (gate) links.TryGetValue(device, out link);
        if (link is not { Peer.Files: true }) return null;
        var transfer = Track(new Transfer(Guid.NewGuid(), device, link.Peer.Name, incoming: false, name ?? FileNames.NameFor(files),
            files.Count, files.Sum(f => f.Size), OnTransferChanged));
        link.Send(transfer, files);
        return transfer;
    }

    Transfer? OnIncomingFiles(PeerLink link, FileBeginMessage begin)
    {
        if (FileSaver is null) return null;
        return Track(new Transfer(begin.Id, link.Peer.Device, link.Peer.Name, incoming: true, Core.Room.CleanName(begin.Name) is { Length: > 0 } n ? n : "파일",
            begin.Count, begin.Size, OnTransferChanged));
    }

    Transfer Track(Transfer transfer)
    {
        lock (transfers)
        {
            transfers.Insert(0, transfer);
            // Old finished ones go; running ones stay however many there are.
            for (var i = transfers.Count - 1; i >= 0 && transfers.Count > KeptTransfers; i--)
                if (transfers[i].State != TransferState.Running) transfers.RemoveAt(i);
        }
        Raise(TransfersChanged);
        return transfer;
    }

    void OnTransferChanged(Transfer transfer)
    {
        var now = Environment.TickCount64;
        if (transfer.State == TransferState.Running)
        {
            var last = Volatile.Read(ref transfersShownAt);
            if (now - last < 300 || Interlocked.CompareExchange(ref transfersShownAt, now, last) != last) return;
        }
        else Raise(TransferEnded, transfer);
        Raise(TransfersChanged);
    }

    /// <summary>Takes finished ones off the list.</summary>
    public void ClearTransfers()
    {
        lock (transfers) transfers.RemoveAll(t => t.State != TransferState.Running);
        Raise(TransfersChanged);
    }

    void OnClosed(PeerLink link)
    {
        RelayStream[] carried;
        lock (gate) carried = [.. relays.Values.Where(r => r.Via == link)];
        foreach (var r in carried) r.Finish(tell: false);
        lock (gate)
        {
            if (!IsCurrent(link)) return;
            links.Remove(link.Peer.Device);
            TellPeers();
        }
        Log.Add($"끊김: {link.Peer.Name}, {(Environment.TickCount64 - link.OpenedAt) / 1000}초 만에: {link.Why}");
        // Perhaps only the network blinked: look for it right away.
        Hurry();
        Raise(Changed);
    }

    public void Dispose()
    {
        Leave(forGood: false);
        stop.Cancel();
        listener.Dispose();
        discovery.Dispose();
    }
}
