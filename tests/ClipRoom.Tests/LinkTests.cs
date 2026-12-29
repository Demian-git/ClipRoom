using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using ClipRoom.Core;
using Xunit;

namespace ClipRoom.Tests;

/// <summary>Networks as they are at home: two phones that cannot reach each other, connections that die unnoticed.</summary>
public sealed partial class NodeTests
{
    /// <summary>A PC, and a phone and a tablet between which the Wi-Fi passes nothing while <paramref name="blocked"/>.</summary>
    async Task<(Device Pc, Device Phone, Device Tablet)> Apart(Func<bool> blocked, bool oldPc = false)
    {
        var pc = Add("pc", adjust: o => o with { NoRelay = oldPc });
        pc.Node.Enter(Room.Create("r"));
        bool Lost(IPEndPoint at) => blocked() && at.Port != pc.Node.UdpPort && at.Port != pc.Node.TcpPort;
        var phone = Add("phone", pc, loses: Lost, adjust: o => o with { Blocks = Lost });
        await Join(phone, pc);
        var tablet = Add("tablet", pc, loses: Lost, adjust: o => o with { Blocks = Lost });
        await Join(tablet, pc);
        return (pc, phone, tablet);
    }

    static RoomDevice? On(Device d, Device other) => d.Node.Devices.FirstOrDefault(x => x.Id == other.Id && x.Connected);

    static OutgoingFile Whole(string name, byte[] data) => new(name, data.Length, () => new MemoryStream(data));

    string Folder(Device d)
    {
        var at = Path.Combine(Path.GetTempPath(), "cliproom-links-" + d.Id.ToString("N"));
        d.Node.FileSaver = new FolderSaver(() => at);
        return at;
    }

    [Fact]
    public async Task Two_that_the_network_keeps_apart_connect_through_a_third()
    {
        var blocked = true;
        var (pc, phone, tablet) = await Apart(() => Volatile.Read(ref blocked));
        await Until(() => On(phone, tablet) is { Relayed: true } && On(tablet, phone) is { Relayed: true }, "connected through the PC", 20);
        Assert.False(On(phone, pc)!.Relayed);
        phone.Node.Publish(ClipContent.FromText("hi"));
        await Until(() => tablet.Got.Any(c => c.Content.Text == "hi"), "the clip arrives");

        // Much more than may be on its way at once, both ways at the same time.
        string toTablet = Folder(tablet), toPhone = Folder(phone);
        byte[] one = RandomNumberGenerator.GetBytes(9_000_001), two = RandomNumberGenerator.GetBytes(7_000_003);
        try
        {
            var a = phone.Node.SendFiles(tablet.Id, [Whole("one", one)])!;
            var b = tablet.Node.SendFiles(phone.Id, [Whole("two", two)])!;
            await Until(() => a.State == TransferState.Done && b.State == TransferState.Done, "both files arrive", 30, () => $"{a.State} {a.Done} {b.State} {b.Done}\n{phone.Node.Log}");
            Assert.Equal(one, File.ReadAllBytes(Path.Combine(toTablet, "one")));
            Assert.Equal(two, File.ReadAllBytes(Path.Combine(toPhone, "two")));
        }
        finally { foreach (var at in new[] { toTablet, toPhone }) if (Directory.Exists(at)) Directory.Delete(at, true); }

        // As soon as they reach each other they do without it.
        Volatile.Write(ref blocked, false);
        phone.Node.Hurry();
        await Until(() => On(phone, tablet) is { Relayed: false } && On(tablet, phone) is { Relayed: false }, "directly", 20);
        Off(pc);
        await Until(() => !Sees(phone, pc) && !Sees(tablet, pc), "the PC is off");
        Assert.True(Sees(phone, tablet) && Sees(tablet, phone));
    }

    [Fact]
    public async Task What_a_third_carried_ends_with_it_and_comes_back_with_it()
    {
        var (pc, phone, tablet) = await Apart(() => true);
        await Until(() => Sees(phone, tablet) && Sees(tablet, phone), "connected through the PC", 20);
        pc.Node.Reconnect();
        await Until(() => On(phone, tablet) is null && On(tablet, phone) is null, "both notice");
        await Until(() => On(phone, tablet) is { Relayed: true } && On(tablet, phone) is { Relayed: true }, "again", 20);
    }

    [Fact]
    public async Task An_older_third_cannot_carry_but_nothing_breaks()
    {
        var (pc, phone, tablet) = await Apart(() => true, oldPc: true);
        await Task.Delay(3000);
        Assert.True(Sees(phone, pc) && Sees(tablet, pc) && Sees(pc, phone) && Sees(pc, tablet));
        Assert.False(Sees(phone, tablet));
        Assert.Equal((2, 1, 1), (pc.Node.LinksMade, phone.Node.LinksMade, tablet.Node.LinksMade));
        // What to look for when a user reports this.
        await Until(() => (phone.Node.Log.ToString() + tablet.Node.Log).Contains("직접 연결 안 됨"), "the log says why", 15);
    }

    [Fact]
    public async Task Two_phones_find_each_other_after_a_restart_where_they_were()
    {
        // Neither hears the other's announcements, and no PC is there to introduce them.
        var pc = Add("pc");
        pc.Node.Enter(Room.Create("r"));
        var phone = Add("phone", pc, loses: _ => false);
        await Join(phone, pc);
        var tablet = Add("tablet", pc);
        await Join(tablet, pc);
        await Until(() => Sees(phone, tablet) && Sees(tablet, phone), "together");

        List<Device> back = [];
        var saved = new[] { phone, tablet }.Select(d => (d, d.Node.Membership!, d.Node.Places, d.Node.TcpPort)).ToArray();
        foreach (var (d, _, _, _) in saved) { d.Dispose(); devices.Remove(d); }
        pc.Dispose();
        devices.Remove(pc);
        foreach (var (d, membership, places, port) in saved)
        {
            var again = Add("again", id: d.Id, keys: d.Keys, loses: _ => true, adjust: o => o with { TcpPort = port });
            again.Node.Enter(membership, places);
            back.Add(again);
        }
        await Until(() => Sees(back[0], back[1]) && Sees(back[1], back[0]), "together again");
    }

    [Fact]
    public async Task Two_that_met_only_through_a_third_find_each_other_when_it_is_off()
    {
        // The Wi-Fi never passes an announcement between them, and a connection only later.
        var blocked = true;
        var pc = Add("pc");
        pc.Node.Enter(Room.Create("r"));
        bool Between(IPEndPoint at) => at.Port != pc.Node.UdpPort && at.Port != pc.Node.TcpPort;
        NodeOptions Closed(NodeOptions o) => o with { Blocks = at => Volatile.Read(ref blocked) && Between(at) };
        var phone = Add("phone", pc, loses: Between, adjust: Closed);
        await Join(phone, pc);
        var tablet = Add("tablet", pc, loses: Between, adjust: Closed);
        await Join(tablet, pc);
        await Until(() => On(phone, tablet) is { Relayed: true } && On(tablet, phone) is { Relayed: true }, "through the PC", 20);
        // Until both have tried in vain to do without it.
        await Task.Delay(3000);

        Off(pc);
        await Until(() => On(phone, tablet) is null && On(tablet, phone) is null, "the PC is off");
        Volatile.Write(ref blocked, false);
        phone.Node.Hurry();
        await Until(() => On(phone, tablet) is { Relayed: false } && On(tablet, phone) is { Relayed: false }, "directly", 30);
    }

    [Fact]
    public async Task A_scanned_ticket_is_enough_where_no_announcement_gets_through()
    {
        var phone = Add("phone", loses: _ => true);
        phone.Node.Enter(Room.Create("r"));
        await phone.Node.InviteAsync();
        var ticket = Ticket.Parse(phone.Node.Ticket!.ToString())! with { Host = IPAddress.Loopback };
        var tablet = Add("tablet", loses: _ => true);
        Assert.Equal(JoinResult.Joined, (await tablet.Node.JoinAsync(ticket)).Result);
        await Until(() => Sees(phone, tablet) && Sees(tablet, phone), "connected");
    }

    [Fact]
    public async Task An_address_that_another_device_has_now_does_not_disturb_the_connection_to_that_one()
    {
        var pc = Add("pc");
        pc.Node.Enter(Room.Create("r"));
        // The smaller id: what it dials takes the place of what was there.
        var phone = Add("phone", pc, new Guid(1, 0, 0, new byte[8]));
        await Join(phone, pc);
        var tablet = Add("tablet", pc);
        await Join(tablet, pc);
        await Until(() => Sees(phone, tablet) && Sees(tablet, phone), "together");

        // The PC is off, and the router has given its address to the tablet.
        var membership = phone.Node.Membership!;
        foreach (var d in new[] { pc, phone }) { d.Dispose(); devices.Remove(d); }
        var again = Add("again", tablet, phone.Id, phone.Keys);
        again.Node.Enter(membership, [new PeerAddress(pc.Id, "127.0.0.1", tablet.Node.UdpPort, tablet.Node.TcpPort)]);
        await Until(() => Sees(again, tablet) && Sees(tablet, again), "together again");
        await Task.Delay(3000);
        Assert.Equal(1, again.Node.LinksMade);
    }

    [Fact]
    public async Task Both_sending_much_at_once_do_not_wait_for_each_other_forever()
    {
        // Every ping wants an answer in the middle of it.
        var a = Add("A", adjust: o => o with { PingEvery = TimeSpan.FromMilliseconds(5), SilenceLimit = TimeSpan.FromSeconds(8) });
        a.Node.Enter(Room.Create("r"));
        var b = Add("B", a, adjust: o => o with { PingEvery = TimeSpan.FromMilliseconds(5), SilenceLimit = TimeSpan.FromSeconds(8) });
        await Join(b, a);
        string toA = Folder(a), toB = Folder(b);
        var data = RandomNumberGenerator.GetBytes(60_000_000);
        try
        {
            var one = a.Node.SendFiles(b.Id, [Whole("one", data)])!;
            var two = b.Node.SendFiles(a.Id, [Whole("two", data)])!;
            await Until(() => one.State != TransferState.Running && two.State != TransferState.Running, "both end", 40, () => $"{one.State} {one.Done} {two.State} {two.Done} {a.Node.Log}");
            Assert.Equal((TransferState.Done, TransferState.Done), (one.State, two.State));
        }
        finally { foreach (var at in new[] { toA, toB }) if (Directory.Exists(at)) Directory.Delete(at, true); }
    }

    [Fact]
    public async Task A_change_of_network_leaves_connections_alone_that_still_work()
    {
        var (a, b, c) = await Three();
        var made = (a.Node.LinksMade, b.Node.LinksMade, c.Node.LinksMade);
        a.Node.NetworkChanged("test");
        a.Node.Woke();
        await Task.Delay(1500);
        Assert.Equal(made, (a.Node.LinksMade, b.Node.LinksMade, c.Node.LinksMade));
        Assert.True(devices.All(d => d.Node.Members.Count == 2));
    }

    /// <summary>Both ends of one connection, over sockets that take little at once.</summary>
    static async Task<(PeerLink A, PeerLink B)> Narrow()
    {
        using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { ReceiveBufferSize = 8192 };
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(1);
        var dialed = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { SendBufferSize = 8192 };
        await dialed.ConnectAsync(listener.LocalEndPoint!);
        var taken = await listener.AcceptAsync();
        var room = Room.Create("r");
        Task<PeerLink> Open(Socket socket, bool dials)
        {
            var (secret, key) = Primitives.NewIdentity();
            return PeerLink.OpenAsync(socket, [room], new HelloMessage(Guid.NewGuid(), Guid.NewGuid(), "x", "test", key, Relay: true), secret, dials, Options, default);
        }
        var (a, b) = (Open(dialed, true), Open(taken, false));
        return (await a, await b);
    }

    [Fact]
    public async Task Giving_up_on_a_carried_connection_leaves_the_one_that_carries_it_whole()
    {
        var (phone, pc) = await Narrow();
        using (phone)
        using (pc)
        {
            phone.Start();
            // The PC does not read yet, so this gets stuck in the middle of a frame.
            var carried = new RelayStream(phone, Guid.NewGuid(), 1, _ => { });
            using var given = new CancellationTokenSource();
            var sending = Task.Run(async () => { while (true) await carried.WriteAsync(new byte[60_000], given.Token); });
            await Task.Delay(500);
            Assert.False(sending.IsCompleted);
            given.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sending);

            var got = new TaskCompletionSource<string>();
            pc.ClipArrived += (_, c) => got.TrySetResult(c.Content.Text);
            pc.Closed += l => got.TrySetResult("closed: " + l.Why);
            pc.Start();
            phone.Send(new Clip(new ClipStamp(1, Guid.NewGuid()), "x", ClipContent.FromText("still here"), DateTimeOffset.Now));
            Assert.Equal("still here", await got.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        }
    }

    /// <summary>Passes bytes on in both directions, until it is told to swallow them.</summary>
    sealed class Wall : IDisposable
    {
        readonly TcpListener listener = new(IPAddress.Loopback, 0);
        readonly List<TcpClient> open = [];
        public volatile bool Swallows;
        public int Port => ((IPEndPoint)listener.LocalEndpoint).Port;

        public Wall(int to)
        {
            listener.Start();
            _ = Task.Run(async () =>
            {
                while (true)
                {
                    var near = await listener.AcceptTcpClientAsync();
                    var far = new TcpClient();
                    await far.ConnectAsync(IPAddress.Loopback, to);
                    open.AddRange([near, far]);
                    foreach (var (a, b) in new[] { (near, far), (far, near) })
                        _ = Task.Run(async () =>
                        {
                            var some = new byte[65536];
                            while (true)
                            {
                                var n = await a.GetStream().ReadAsync(some);
                                if (n == 0) break;
                                if (!Swallows) await b.GetStream().WriteAsync(some.AsMemory(0, n));
                            }
                        });
                }
            });
        }

        public void Dispose() { listener.Dispose(); open.ForEach(o => o.Dispose()); }
    }

    [Fact]
    public async Task A_connection_that_died_unnoticed_is_replaced_as_soon_as_the_other_side_calls()
    {
        // Neither the silence limit nor anything else would end it within this test.
        NodeOptions Patient(NodeOptions o) => o with { PingEvery = TimeSpan.FromSeconds(60), SilenceLimit = TimeSpan.FromSeconds(60) };
        var a = Add("A", adjust: Patient);
        a.Node.Enter(Room.Create("r"));
        var b = Add("B", a, adjust: Patient);
        await Join(b, a);
        var membership = b.Node.Membership!;
        b.Dispose();
        devices.Remove(b);
        await Until(() => a.Node.Members.Count == 0, "B is off");

        // B is back, but its only way to A is a wall that will go up without either noticing.
        using var wall = new Wall(a.Node.TcpPort);
        var again = Add("B", id: b.Id, keys: b.Keys, adjust: Patient);
        again.Node.Enter(membership, [new PeerAddress(a.Id, "127.0.0.1", 1, wall.Port)]);
        await Until(() => Sees(a, again) && Sees(again, a), "through the wall");
        wall.Swallows = true;
        await Task.Delay(3200);

        // B notices first (its Wi-Fi changed) and calls; A must not insist that it is connected already.
        again.Node.Reconnect();
        await Until(() => !Sees(again, a), "B gave up");
        again.Node.SetAddress(a.Address);
        var made = a.Node.LinksMade;
        await Until(() => a.Node.LinksMade > made && Sees(a, again) && Sees(again, a), "a new connection", 15);
    }

    [Fact]
    public async Task An_app_that_fails_on_the_news_stays_connected_and_findable()
    {
        var a = Add("A");
        a.Node.Changed += () => throw new ObjectDisposedException("screen");
        a.Node.ClipReceived += _ => throw new InvalidOperationException("clipboard");
        a.Node.Enter(Room.Create("r"));
        var b = Add("B", a);
        await Join(b, a);
        b.Node.Publish(ClipContent.FromText("one"));
        await Until(() => a.Got.Count == 1, "arrives");
        await Task.Delay(500);
        var made = a.Node.LinksMade;
        b.Node.Publish(ClipContent.FromText("two"));
        await Until(() => a.Got.Count == 2, "over the same connection");
        Assert.Equal(made, a.Node.LinksMade);
        // Someone new is still heard.
        await Join(Add("C", a), a);
    }

    [Fact]
    public void The_log_counts_what_repeats_and_survives_a_restart()
    {
        var path = Path.GetTempFileName();
        try
        {
            var log = new ConnectionLog(path);
            for (var i = 0; i < 5; i++) log.Add("태블릿에 연결 안 됨", "tablet");
            log.Add("태블릿이 거절함", "tablet");
            log.Add("연결됨");
            var lines = new ConnectionLog(path).ToString().Split('\n');
            Assert.Equal(4, lines.Length);
            Assert.EndsWith("(이후 4번 더)", lines[1]);
            Assert.EndsWith("연결됨", lines[3]);
        }
        finally { File.Delete(path); }
    }
}
