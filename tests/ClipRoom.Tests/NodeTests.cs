using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using ClipRoom.Core;
using Xunit;

namespace ClipRoom.Tests;

/// <summary>Real sockets on loopback. Nodes find each other through a typed address, as broadcast does not work there.</summary>
public sealed partial class NodeTests : IDisposable
{
    readonly List<Device> devices = [];

    sealed class Device : IDisposable
    {
        public readonly ClipNode Node;
        public readonly ConcurrentQueue<Clip> Got = new();
        public readonly Guid Id;
        public readonly (byte[] Secret, byte[] Public) Keys;
        public readonly ConcurrentQueue<Guest> Asked = new();
        /// <summary>What its user does when a guest knocks. Null: nothing yet.</summary>
        public bool? Says = true;
        public bool Evicted;

        public Device(string name, Guid? id = null, (byte[], byte[])? keys = null, Func<IPEndPoint, bool>? loses = null, bool asleep = false, Func<NodeOptions, NodeOptions>? adjust = null)
        {
            Id = id ?? Guid.NewGuid();
            Keys = keys ?? Primitives.NewIdentity();
            var options = new NodeOptions
            {
                DeviceId = Id, DeviceName = name, Platform = "test", UdpPort = 0, TcpPort = 0,
                Broadcast = false, Bind = IPAddress.Loopback, BeaconEvery = TimeSpan.FromMilliseconds(200),
                Secret = Keys.Secret, PublicKey = Keys.Public, Loses = loses,
                PingEvery = TimeSpan.FromMilliseconds(200), SilenceLimit = TimeSpan.FromMilliseconds(1000), Asleep = asleep,
                ProbeTime = TimeSpan.FromMilliseconds(600), RelayAfter = TimeSpan.FromMilliseconds(500),
            };
            Node = new ClipNode(adjust?.Invoke(options) ?? options);
            Node.ClipReceived += Got.Enqueue;
            Node.GuestArrived += g => { Asked.Enqueue(g); if (Says is { } answer) Node.Answer(g.Id, answer); };
            Node.Evicted += _ => Evicted = true;
            Node.Start();
        }

        public IPEndPoint Address => new(IPAddress.Loopback, Node.UdpPort);
        public void Dispose() => Node.Dispose();
    }

    Device Add(string name, Device? knows = null, Guid? id = null, (byte[], byte[])? keys = null, Func<IPEndPoint, bool>? loses = null, bool asleep = false, Func<NodeOptions, NodeOptions>? adjust = null)
    {
        var d = new Device(name, id, keys, loses, asleep, adjust);
        if (knows is not null) d.Node.SetAddress(knows.Address);
        devices.Add(d);
        return d;
    }

    public void Dispose() => devices.ForEach(d => d.Dispose());

    static readonly NodeOptions Options = new() { DeviceId = Guid.NewGuid(), DeviceName = "x", Platform = "test" };

    /// <summary>Closes the app of this device and returns how to start it again.</summary>
    Func<Device?, Device> Off(Device d)
    {
        var saved = d.Node.Membership!;
        d.Dispose();
        devices.Remove(d);
        return knows =>
        {
            var again = Add("again", knows, d.Id, d.Keys);
            again.Node.Enter(saved);
            return again;
        };
    }

    async Task<(Device A, Device B, Device C)> Three()
    {
        var a = Add("A");
        a.Node.Enter(Room.Create("r"));
        var b = Add("B", a);
        await Join(b, a);
        var c = Add("C", a);
        await Join(c, a);
        c.Node.SetAddress(b.Address);
        await Until(() => devices.All(d => d.Node.Members.Count == 2), "everyone sees everyone");
        return (a, b, c);
    }

    [Fact]
    public async Task Two_that_cannot_hear_each_other_meet_through_a_third()
    {
        // The phone and the tablet know only the PC.
        var pc = Add("pc");
        pc.Node.Enter(Room.Create("r"));
        var phone = Add("phone", pc);
        await Join(phone, pc);
        var tablet = Add("tablet", pc);
        await Join(tablet, pc);
        await Until(() => Sees(phone, tablet) && Sees(tablet, phone), "the PC brings them together");
        phone.Node.Publish(ClipContent.FromText("hi"));
        await Until(() => tablet.Got.Count == 1 && pc.Got.Count == 1, "the clip arrives");

        // Without the PC they still find each other again where they were.
        Off(pc);
        await Until(() => !Sees(phone, pc) && !Sees(tablet, pc), "the PC is off");
        phone.Node.Reconnect();
        Assert.False(Sees(phone, tablet));
        await Until(() => Sees(phone, tablet) && Sees(tablet, phone), "together again");
    }

    [Fact]
    public async Task Two_whose_packets_get_lost_still_connect_through_a_third()
    {
        // This Wi-Fi passes connections between the phone and the tablet, but no packets.
        var pc = Add("pc");
        pc.Node.Enter(Room.Create("r"));
        var port = pc.Node.UdpPort;
        var phone = Add("phone", pc, loses: from => from.Port != port);
        await Join(phone, pc);
        var tablet = Add("tablet", pc, loses: from => from.Port != port);
        await Join(tablet, pc);
        await Until(() => Sees(phone, tablet) && Sees(tablet, phone), "connected without a packet");
        // One connection, and it stays.
        await Task.Delay(3000);
        Assert.True(Sees(phone, tablet) && Sees(tablet, phone));
        phone.Node.Publish(ClipContent.FromText("hi"));
        await Until(() => tablet.Got.Count == 1 && pc.Got.Count == 1, "the clip arrives");

        phone.Node.Reconnect();
        Assert.False(Sees(phone, tablet));
        await Until(() => Sees(phone, tablet) && Sees(tablet, phone), "together again", 20);
    }

    [Fact]
    public async Task A_sleeping_phone_stays_connected_by_answering_pings()
    {
        var pc = Add("PC");
        pc.Node.Enter(Room.Create("r"));
        var phone = Add("phone", pc, asleep: true);
        await Join(phone, pc);
        await Until(() => pc.Node.Members.Count == 1 && phone.Node.Members.Count == 1, "connected");
        var made = (pc.Node.LinksMade, phone.Node.LinksMade);
        // Several times the silence the PC accepts, with no ping from the phone.
        await Task.Delay(3500);
        Assert.Equal(made, (pc.Node.LinksMade, phone.Node.LinksMade));
        Assert.True(pc.Node.Publish(ClipContent.FromText("still there")));
        await Until(() => phone.Got.Any(c => c.Content.Text == "still there"), "the clip arrives");
    }

    [Fact]
    public async Task A_device_that_left_is_not_looked_for()
    {
        var (a, b, c) = await Three();
        c.Node.Leave();
        await Until(() => a.Node.Members.Count == 1 && b.Node.Members.Count == 1, "C is gone");
        await Task.Delay(1000);
        Assert.Empty(c.Node.Members);
        Assert.Equal((1, 1), (a.Node.Devices.Count, b.Node.Devices.Count));
    }

    static bool Sees(Device a, Device b) => a.Node.Members.Any(m => m.Id == b.Id);

    static async Task Until(Func<bool> ok, string what, int seconds = 10, Func<string>? state = null)
    {
        var end = Environment.TickCount64 + seconds * 1000;
        while (!ok())
        {
            Assert.True(Environment.TickCount64 < end, $"Timed out: {what} {state?.Invoke()}");
            await Task.Delay(20);
        }
    }

    static async Task<Room> Join(Device d, Device host)
    {
        var invite = host.Node.Invite ?? await host.Node.InviteAsync();
        var (result, joined) = await d.Node.JoinAsync(await Listed(d, invite!), invite!.Code);
        Assert.Equal(JoinResult.Joined, result);
        await Until(() => d.Node.Members.Any(m => m.Id == host.Id) && host.Node.Members.Any(m => m.Id == d.Id), "connected");
        return joined!;
    }

    static async Task<NearbyRoom> Listed(Device d, Invite invite)
    {
        await Until(() => d.Node.NearbyRooms.Any(r => r.Invite == invite.Id), "room is listed");
        return d.Node.NearbyRooms.First(r => r.Invite == invite.Id);
    }

    [Fact]
    public async Task A_device_with_another_version_is_pointed_out()
    {
        var a = Add("A");
        Assert.False(a.Node.OtherVersionNearby);
        using var old = new System.Net.Sockets.UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var query = System.Text.Encoding.UTF8.GetBytes("""{"app":"cliproom/1","type":"query"}""");
        await old.SendAsync(query, a.Address);
        await Until(() => a.Node.OtherVersionNearby, "the old one is noticed");
    }

    [Fact]
    public async Task Photos_that_look_alike_all_arrive()
    {
        ClipContent.LookAt = ClipRoom.Desktop.PictureLook.Of;
        // Pages of a document: the same picture to the eye of ImageLook.
        using var page = new SkiaSharp.SKBitmap(640, 480);
        page.Erase(SkiaSharp.SKColors.White);
        ClipContent Photo(int quality) { using var data = page.Encode(SkiaSharp.SKEncodedImageFormat.Jpeg, quality); return ClipContent.FromImage(data.ToArray()); }
        var photos = new[] { Photo(95), Photo(60), Photo(20) };
        Assert.True(photos[0].SameAs(photos[1]) && !photos[0].Equal(photos[1]) && !photos[1].Equal(photos[2]));

        var a = Add("phone");
        a.Node.Enter(Room.Create("r"));
        var b = Add("pc", a);
        await Join(b, a);
        foreach (var photo in photos) Assert.True(a.Node.Publish(photo, taken: true));
        await Until(() => b.Got.Count == 3, "all three");
        Assert.Equal(photos.Select(p => Convert.ToHexString(p.Hash)), b.Got.Select(c => Convert.ToHexString(c.Content.Hash)));
        Assert.Equal((3, 3), (a.Node.History.Count, b.Node.History.Count));
        // Something copied right after them does not push them aside.
        var more = Enumerable.Range(1, 8).Select(i => { var big = new byte[600_000]; Random.Shared.NextBytes(big); return ClipContent.FromImage(big); }).ToArray();
        foreach (var photo in more) Assert.True(a.Node.Publish(photo, taken: true));
        a.Node.Publish(ClipContent.FromText("끝"));
        await Until(() => b.Got.Count == 12, "the big ones and the text");
        Assert.Equal(more.Select(p => Convert.ToHexString(p.Hash)), b.Got.Skip(3).Take(8).Select(c => Convert.ToHexString(c.Content.Hash)));
        Assert.Equal("끝", b.Got.Last().Content.Text);
        Assert.True(a.Node.Publish(photos[2], taken: true));
        // The same photo twice, and one that a clipboard saved anew, are still nothing new.
        Assert.False(a.Node.Publish(photos[2], taken: true));
        await Until(() => b.Got.Count == 13, "the last one");
        Assert.False(b.Node.Publish(Photo(80)));
    }

    [Fact]
    public async Task Text_and_image_reach_the_other_device_both_ways()
    {
        var a = Add("A");
        var room = Room.Create("거실");
        a.Node.Enter(room);
        var b = Add("B", a);
        var joined = await Join(b, a);
        Assert.Equal("거실", joined.Name);
        Assert.Equal("B", Assert.Single(a.Node.Members).Name);

        Assert.True(a.Node.Publish(ClipContent.FromText("안녕\r\n하세요 👋")));
        await Until(() => b.Got.Count == 1, "text arrives");
        Assert.Equal("안녕\n하세요 👋", b.Got.Last().Content.Text);
        Assert.Equal("A", b.Got.Last().OriginName);

        var png = RandomNumberGenerator.GetBytes(5_000_000);
        Assert.True(b.Node.Publish(ClipContent.FromImage(png)));
        await Until(() => a.Got.Count == 1, "image arrives");
        Assert.Equal(png, a.Got.Last().Content.Data);
    }

    [Fact]
    public async Task Echo_of_a_received_clip_is_not_sent_back()
    {
        var a = Add("A");
        var room = Room.Create("r");
        a.Node.Enter(room);
        var b = Add("B", a);
        await Join(b, a);
        a.Node.Publish(ClipContent.FromText("x\ny"));
        await Until(() => b.Got.Count == 1, "arrives");
        Assert.False(b.Node.Publish(ClipContent.FromText("x\r\ny")));
        await Task.Delay(300);
        Assert.Empty(a.Got);
    }

    [Fact]
    public async Task Wrong_code_is_refused_and_nothing_leaks()
    {
        var a = Add("A");
        a.Node.Enter(Room.Create("r"));
        a.Node.Publish(ClipContent.FromText("secret"));
        var invite = await a.Node.InviteAsync();
        var b = Add("B", a);
        var (result, joined) = await b.Node.JoinAsync(await Listed(b, invite!), InviteCode.New(8));
        Assert.Equal(JoinResult.WrongCode, result);
        Assert.Null(joined);
        Assert.Null(b.Node.Room);
        Assert.Empty(a.Node.Members);
        Assert.Empty(b.Got);
        // And the right code still works afterwards.
        await Join(b, a);
    }

    [Fact]
    public async Task Guessing_closes_a_short_invite_and_locks_a_standing_one()
    {
        var a = Add("A");
        a.Node.Enter(Room.Create("r"));
        foreach (var standing in new[] { false, true })
        {
            var invite = (await a.Node.InviteAsync(standing))!;
            Assert.Equal(standing ? 12 : 8, invite.Code.Length);
            for (var i = 0; i < 20; i++) invite.Failed();
            Assert.False(invite.TakesGuests);
            Assert.Equal(!standing, a.Node.Invite is null);
            if (!standing) continue;
            var b = Add("B", a);
            Assert.NotEqual(JoinResult.Joined, (await b.Node.JoinAsync(await Listed(b, invite), invite.Code, TimeSpan.FromSeconds(2))).Result);
        }
    }

    [Fact]
    public async Task Standing_invite_lets_several_in_and_survives_a_restart()
    {
        var a = Add("A");
        var room = Room.Create("r");
        a.Node.Enter(room);
        var invite = (await a.Node.InviteAsync(standing: true))!;
        Assert.Null(invite.Until);
        await Join(Add("B", a), a);
        a.Dispose();
        devices.Remove(a);

        var again = Add("A", id: a.Id, keys: a.Keys);
        again.Node.Enter(room);
        var reopened = await again.Node.InviteAsync(() => Invite.Reopen(new SavedInvite(invite.Id, invite.Code)));
        Assert.Equal(invite.Code, reopened!.Code);
        await Join(Add("C", again), again);
    }

    [Fact]
    public async Task Expired_or_ended_invite_lets_nobody_in()
    {
        var a = Add("A");
        a.Node.Enter(Room.Create("r"));
        var invite = (await a.Node.InviteAsync(() => Invite.Short(TimeSpan.FromSeconds(2))))!;
        var b = Add("B", a);
        var seen = await Listed(b, invite);
        await Until(() => a.Node.Invite is null, "expires");
        Assert.NotEqual(JoinResult.Joined, (await b.Node.JoinAsync(seen, invite.Code, TimeSpan.FromSeconds(2))).Result);
    }

    [Fact]
    public async Task A_stranger_on_the_network_learns_nothing()
    {
        var a = Add("A-device-name");
        a.Node.Enter(Room.Create("secret-room-name"));
        a.Node.Publish(ClipContent.FromText("secret"));

        // UDP: no invite is open, so a query gets no answer, and member talk is unreadable.
        using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        a.Node.SetAddress((IPEndPoint)udp.Client.LocalEndPoint!);
        await udp.SendAsync("{\"app\":\"cliproom/3\",\"type\":\"query\"}"u8.ToArray(), a.Address);
        var packets = new List<string>();
        for (var i = 0; i < 5; i++) packets.Add(Encoding.UTF8.GetString((await udp.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(5))).Buffer));
        Assert.All(packets, p => Assert.Contains("\"type\":\"room\"", p));
        Assert.All(packets, p => Assert.DoesNotContain("secret", p));
        Assert.All(packets, p => Assert.DoesNotContain(a.Id.ToString(), p));
        Assert.Equal(packets.Count, packets.Distinct().Count());

        // TCP: without the room key the port hangs up and sends not one byte, in either mode.
        foreach (byte mode in new byte[] { 1, 2 })
        {
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(IPAddress.Loopback, a.Node.TcpPort);
            var hello = RandomNumberGenerator.GetBytes(SecureChannel.PrologueSize);
            "CLR3"u8.CopyTo(hello);
            hello[4] = mode;
            using var key = new EphemeralKey();
            key.WritePublic(hello.AsSpan(5));
            await tcp.GetStream().WriteAsync(hello);
            var got = 0;
            try { got = await tcp.GetStream().ReadAsync(new byte[1]).AsTask().WaitAsync(TimeSpan.FromSeconds(10)); } catch (IOException) { }
            Assert.Equal(0, got);
        }
        Assert.Empty(a.Node.Members);
    }

    [Fact]
    public async Task A_scanned_ticket_is_enough_without_discovery()
    {
        var a = Add("A");
        a.Node.Enter(Room.Create("r"));
        await a.Node.InviteAsync();
        var ticket = Ticket.Parse(a.Node.Ticket!.ToString())! with { Host = IPAddress.Loopback };
        var b = Add("B");
        var (result, _) = await b.Node.JoinAsync(ticket);
        Assert.Equal(JoinResult.Joined, result);
        await Until(() => a.Node.Members.Count == 1 && b.Node.Members.Count == 1, "connected");
    }

    [Fact]
    public void Tickets_are_parsed_strictly()
    {
        var ticket = new Ticket(Guid.NewGuid(), "ABCD1234", IPAddress.Parse("192.168.0.7"), 47811, 47810);
        Assert.Equal(ticket, Ticket.Parse(ticket.ToString()));
        Assert.InRange(ticket.Qr().GetLength(0), 21, 41);
        foreach (var bad in new[] { null, "", "https://example.com", "CLIPROOM:x:ABCD1234:1.2.3.4:1:1", ticket.ToString().Replace("47811", "0"), ticket.ToString().Replace("ABCD1234", "ABC") })
            Assert.Null(Ticket.Parse(bad));
    }

    [Fact]
    public async Task Rooms_with_the_same_name_stay_apart()
    {
        var a = Add("A");
        a.Node.Enter(Room.Create("우리집"));
        var b = Add("B", a);
        b.Node.Enter(Room.Create("우리집"));
        await Task.Delay(1500);
        Assert.Empty(a.Node.Members);
        Assert.Empty(b.Node.Members);
    }

    [Fact]
    public async Task Members_form_a_mesh_and_go_on_without_the_creator()
    {
        var a = Add("A");
        var room = Room.Create("r");
        a.Node.Enter(room);
        var b = Add("B", a);
        await Join(b, a);
        var c = Add("C", a);
        await Join(c, a);
        c.Node.SetAddress(b.Address);
        await Until(() => devices.All(d => d.Node.Members.Count == 2), "everyone sees everyone");

        a.Node.Leave();
        await Until(() => b.Node.Members.Count == 1 && c.Node.Members.Count == 1, "creator is gone");
        b.Node.Publish(ClipContent.FromText("still here"));
        await Until(() => c.Got.Any(x => x.Content.Text == "still here"), "arrives without the creator");
    }

    [Fact]
    public async Task Late_joiner_gets_the_latest_clip_only()
    {
        var a = Add("A");
        var room = Room.Create("r");
        a.Node.Enter(room);
        a.Node.Publish(ClipContent.FromText("old"));
        a.Node.Publish(ClipContent.FromText("new"));
        var b = Add("B", a);
        await Join(b, a);
        await Until(() => b.Got.Count > 0, "arrives");
        await Task.Delay(200);
        Assert.Equal("new", Assert.Single(b.Got).Content.Text);
    }

    [Fact]
    public void A_copy_noticed_late_yields_to_a_newer_one()
    {
        var a = Add("A");
        a.Node.Enter(Room.Create("r"));
        var earlier = DateTimeOffset.Now.AddMinutes(-1);
        Assert.True(a.Node.Publish(ClipContent.FromText("now")));
        Assert.False(a.Node.Publish(ClipContent.FromText("earlier"), earlier));
        Assert.True(a.Node.Publish(ClipContent.FromText("next"), DateTimeOffset.Now.AddSeconds(5)));
    }

    [Fact]
    public async Task Devices_agree_when_they_copy_at_the_same_moment()
    {
        var a = Add("A");
        var room = Room.Create("r");
        a.Node.Enter(room);
        var b = Add("B", a);
        await Join(b, a);
        for (var i = 0; i < 50; i++)
        {
            var n = i;
            await Task.WhenAll(
                Task.Run(() => a.Node.Publish(ClipContent.FromText($"a{n}"))),
                Task.Run(() => b.Node.Publish(ClipContent.FromText($"b{n}"))));
        }
        await Until(() => a.Node.History[0].Content.Text == b.Node.History[0].Content.Text
            && a.Node.History[0].Content.Text.EndsWith("49"), "both settle on one clip");
    }

    [Fact]
    public async Task A_newer_clip_overtakes_a_large_one()
    {
        var a = Add("A");
        var room = Room.Create("r");
        a.Node.Enter(room);
        var b = Add("B", a);
        await Join(b, a);
        a.Node.Publish(ClipContent.FromImage(new byte[30_000_000]));
        a.Node.Publish(ClipContent.FromText("latest"));
        await Until(() => b.Got.Any(c => c.Content.Text == "latest"), "latest arrives");
        Assert.Equal("latest", b.Node.History[0].Content.Text);
        Assert.Single(a.Node.Members);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Saved_room_reconnects_after_a_restart(bool smaller)
    {
        var (low, high) = (new Guid("00000000-0000-0000-0000-000000000001"), new Guid("f0000000-0000-0000-0000-000000000001"));
        var a = Add("A", id: smaller ? low : high);
        var room = Room.Create("r");
        a.Node.Enter(room);
        var b = Add("B", a, smaller ? high : low);
        var saved = await Join(b, a);
        b.Dispose();
        devices.Remove(b);
        a.Node.Publish(ClipContent.FromText("while away"));

        var again = Add("B", a, b.Id, b.Keys);
        again.Node.Enter(saved);
        await Until(() => again.Got.Any(c => c.Content.Text == "while away"), "catches up");
        Assert.Single(a.Node.Members);
    }

    [Fact]
    public async Task Reconnect_after_network_change_settles_on_one_link()
    {
        var a = Add("A");
        var room = Room.Create("r");
        a.Node.Enter(room);
        var b = Add("B", a);
        await Join(b, a);
        for (var i = 0; i < 5; i++)
        {
            b.Node.Reconnect();
            await Until(() => a.Node.Members.Count == 1 && b.Node.Members.Count == 1, "back");
        }
        b.Node.Publish(ClipContent.FromText("ok"));
        await Until(() => a.Got.Any(c => c.Content.Text == "ok"), "arrives", 20);
    }

    [Fact]
    public async Task Garbage_on_the_ports_does_no_harm()
    {
        var a = Add("A");
        var room = Room.Create("r");
        a.Node.Enter(room);
        using (var udp = new UdpClient())
            foreach (var junk in new[] { "", "{", "null", "[]", "{\"app\":\"cliproom/3\"}", "{\"app\":\"cliproom/3\",\"type\":\"invite\",\"invite\":\"x\"}", "{\"app\":\"cliproom/3\",\"type\":\"room\",\"sealed\":\"AAAA\"}" })
                await udp.SendAsync(Encoding.UTF8.GetBytes(junk), a.Address);
        var b = Add("B", a);
        await Join(b, a);
        b.Node.Publish(ClipContent.FromText("fine"));
        await Until(() => a.Got.Count == 1, "arrives");
    }

    [Fact]
    public async Task Traffic_is_not_readable_and_tampering_is_noticed()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var dial = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await dial.ConnectAsync(listener.LocalEndpoint);
        using var accepted = await listener.AcceptSocketAsync();
        var room = Room.Create("r");
        var one = SecureChannel.OpenMemberAsync(dial, [room], true, default);
        var two = SecureChannel.OpenMemberAsync(accepted, [Room.Create("other"), room], false, default);
        using var x = (await one).Channel;
        using var y = (await two).Channel;
        await x.SendAsync(9, "hello"u8.ToArray(), default);
        var (type, body) = await y.ReceiveAsync(default);
        Assert.Equal(9, type);
        Assert.Equal("hello", Encoding.UTF8.GetString(body.Span));

        await x.SendAsync(9, "plainword"u8.ToArray(), default);
        var raw = new byte[4 + 10 + 16];
        await new NetworkStream(accepted).ReadExactlyAsync(raw);
        Assert.DoesNotContain("plainword", Encoding.Latin1.GetString(raw));
        raw[8] ^= 1;
        await dial.SendAsync(raw);
        await Assert.ThrowsAnyAsync<CryptographicException>(() => y.ReceiveAsync(default));
    }

    // ---- Letting in ----

    [Fact]
    public async Task The_code_alone_does_not_open_the_door()
    {
        var a = Add("A");
        a.Says = null;
        a.Node.Enter(Room.Create("r"));
        a.Node.Publish(ClipContent.FromText("secret"));
        var invite = (await a.Node.InviteAsync(standing: true))!;
        var b = Add("B", a);
        var join = b.Node.JoinAsync(await Listed(b, invite), invite.Code, TimeSpan.FromSeconds(3));
        await Until(() => a.Node.Guests.Count == 1 && b.Node.WaitingForAnswer, "asked");
        Assert.Equal(new Guest(b.Id, "B", "test"), a.Node.Guests[0]);
        // Longer than the time to get through: waiting for a person is not a failure.
        await Task.Delay(4000);
        Assert.False(join.IsCompleted);
        Assert.Null(b.Node.Room);
        Assert.Empty(a.Node.Members);
        Assert.Empty(b.Got);
        Assert.Single(a.Asked);

        a.Node.Answer(b.Id, true);
        Assert.Equal(JoinResult.Joined, (await join).Result);
        await Until(() => Sees(a, b) && Sees(b, a), "connected");
        Assert.Empty(a.Node.Guests);
        Assert.NotNull(a.Node.Invite);
    }

    [Fact]
    public async Task One_broken_connection_is_not_taken_for_a_wrong_code()
    {
        var a = Add("A");
        a.Node.Enter(Room.Create("r"));
        var invite = (await a.Node.InviteAsync())!;
        // In between: the first connection breaks, the others go through.
        using var between = new TcpListener(IPAddress.Loopback, 0);
        between.Start();
        _ = Task.Run(async () =>
        {
            for (var n = 0; ; n++)
            {
                var near = await between.AcceptTcpClientAsync();
                var far = new TcpClient();
                await far.ConnectAsync(IPAddress.Loopback, a.Node.TcpPort);
                if (n == 0)
                {
                    // Both hellos pass, then it breaks while the newcomer waits to hear about its code.
                    var hello = new byte[SecureChannel.PrologueSize];
                    foreach (var (from, to) in new[] { (near, far), (far, near) })
                    {
                        await from.GetStream().ReadExactlyAsync(hello);
                        await to.GetStream().WriteAsync(hello);
                    }
                    await near.GetStream().ReadAsync(new byte[1000]);
                    near.Close();
                    far.Close();
                    continue;
                }
                _ = near.GetStream().CopyToAsync(far.GetStream());
                _ = far.GetStream().CopyToAsync(near.GetStream());
            }
        });
        var b = Add("B");
        var ticket = new Ticket(invite.Id, invite.Code, IPAddress.Loopback, ((IPEndPoint)between.LocalEndpoint).Port, 9);
        Assert.Equal(JoinResult.Joined, (await b.Node.JoinAsync(ticket)).Result);
    }

    [Fact]
    public async Task A_refusal_ends_the_invite()
    {
        var a = Add("A");
        a.Says = false;
        a.Node.Enter(Room.Create("r"));
        var invite = (await a.Node.InviteAsync(standing: true))!;
        var b = Add("B", a);
        var seen = await Listed(b, invite);
        Assert.Equal((JoinResult.Refused, null), await b.Node.JoinAsync(seen, invite.Code));
        Assert.Null(a.Node.Invite);
        a.Says = true;
        Assert.NotEqual(JoinResult.Joined, (await b.Node.JoinAsync(seen, invite.Code, TimeSpan.FromSeconds(2))).Result);
        Assert.Single(a.Asked);
    }

    [Fact]
    public async Task A_wrong_code_asks_nobody_and_a_guest_who_goes_away_is_forgotten()
    {
        var a = Add("A");
        a.Says = null;
        a.Node.Enter(Room.Create("r"));
        var invite = (await a.Node.InviteAsync())!;
        var b = Add("B", a);
        Assert.Equal(JoinResult.WrongCode, (await b.Node.JoinAsync(await Listed(b, invite), InviteCode.New(8))).Result);
        Assert.Empty(a.Asked);
        _ = b.Node.JoinAsync(await Listed(b, invite), invite.Code);
        await Until(() => a.Node.Guests.Count == 1, "asked");
        // Its app is gone before anyone answers.
        b.Dispose();
        devices.Remove(b);
        await Until(() => a.Node.Guests.Count == 0, "forgotten");
        Assert.NotNull(a.Node.Invite);
    }

    // ---- Removing ----

    [Fact]
    public async Task A_removed_device_is_out_and_the_others_go_on()
    {
        var (a, b, c) = await Three();
        var old = a.Node.Room!;
        var invite = (await b.Node.InviteAsync(standing: true))!;
        a.Node.Remove(c.Id);
        await Until(() => c.Evicted && c.Node.Room is null, "C is told");
        await Until(() => Sees(a, b) && Sees(b, a), "A and B are together again");
        Assert.False(old.Key.AsSpan().SequenceEqual(a.Node.Room!.Key));
        Assert.Equal(a.Node.Room.Key, b.Node.Room!.Key);
        Assert.DoesNotContain(a.Node.Devices.Concat(b.Node.Devices), d => d.Id == c.Id);
        // C may know this code.
        Assert.Null(b.Node.Invite);
        b.Node.Publish(ClipContent.FromText("without C"));
        await Until(() => a.Got.Any(x => x.Content.Text == "without C"), "arrives");
        Assert.DoesNotContain(c.Got, x => x.Content.Text == "without C");

        // Let in again, it is a member like any other.
        c.Node.SetAddress(a.Address);
        await Join(c, a);
        c.Node.SetAddress(b.Address);
        await Until(() => Sees(b, c) && Sees(c, b), "B takes it as well");
    }

    [Fact]
    public async Task A_removed_device_that_does_not_obey_stays_out()
    {
        var (a, b, c) = await Three();
        var kept = c.Node.Membership!;
        a.Node.Remove(c.Id);
        await Until(() => c.Evicted && Sees(a, b), "removed");
        // Its app ignores that, and also tries as somebody else with the old key.
        c.Node.Enter(kept);
        var fake = Add("B", a);
        fake.Node.Enter(kept);
        var borrowed = Add("B", a, b.Id);
        borrowed.Node.Enter(kept);
        a.Node.Publish(ClipContent.FromText("private"));
        await Task.Delay(2500);
        Assert.Equal(b.Id, Assert.Single(a.Node.Members).Id);
        foreach (var d in new[] { c, fake, borrowed })
        {
            Assert.DoesNotContain(d.Got, x => x.Content.Text == "private");
            Assert.False(d.Node.Room?.Key.AsSpan().SequenceEqual(a.Node.Room!.Key) ?? false);
        }
    }

    [Fact]
    public async Task Devices_that_were_off_learn_about_it_when_they_come_back()
    {
        var (a, b, c) = await Three();
        var d = Add("D", a);
        await Join(d, a);
        await Until(() => a.Node.Devices.Count == 3, "A knows all");
        var (bBack, cBack) = (Off(b), Off(c));
        await Until(() => a.Node.Members.Count == 1, "B and C are off");
        Assert.Equal(3, a.Node.Devices.Count);
        a.Node.Remove(c.Id);
        await Until(() => Sees(a, d) && d.Node.Devices.Count == 2, "D moved");
        // Twice, so that B is two keys behind.
        a.Node.Remove(d.Id);
        await Until(() => d.Evicted, "D is out too");

        var again = bBack(a);
        await Until(() => Sees(a, again) && Sees(again, a), "B is back with the new key");
        Assert.Equal(a.Node.Room!.Key, again.Node.Room!.Key);
        Assert.Single(again.Node.Devices);
        var lost = cBack(a);
        await Until(() => lost.Evicted, "C is told");
        Assert.Single(a.Node.Members);
    }

    [Fact]
    public async Task Leaving_takes_a_device_off_the_list_and_closing_the_app_does_not()
    {
        var (a, b, c) = await Three();
        b.Node.Leave();
        await Until(() => a.Node.Devices.All(d => d.Id != b.Id), "B left");
        Off(c);
        await Until(() => a.Node.Members.Count == 0, "C is off");
        Assert.Equal(new RoomDevice(c.Id, "C", "test", false), Assert.Single(a.Node.Devices));
    }

    [Fact]
    public async Task Sessions_remember_members_and_keys()
    {
        var dir = Directory.CreateTempSubdirectory();
        var port = 0;
        ClipSession Open(string name) => new(Path.Combine(dir.FullName, name), "test", name, o => o with
        {
            UdpPort = 0, TcpPort = 0, Broadcast = false, Bind = IPAddress.Loopback, BeaconEvery = TimeSpan.FromMilliseconds(200),
        });
        try
        {
            var a = Open("a");
            var b = Open("b");
            await a.CreateAsync("방");
            a.Node.GuestArrived += g => a.Answer(g.Id, true);
            b.SetAddress($"127.0.0.1:{a.Node.UdpPort}");
            await Until(() => b.Node.NearbyRooms.Count == 1, "listed");
            Assert.Equal(JoinResult.Joined, await b.JoinAsync(b.Node.NearbyRooms[0], a.Node.Invite!.Code));
            await Until(() => a.Node.Members.Count == 1 && b.Node.Members.Count == 1, "connected");
            await a.InviteAsync(standing: true);
            var code = a.Node.Invite!.Code;
            b.Dispose();
            a.Dispose();

            a = Open("a");
            Assert.Equal("b", Assert.Single(a.Node.Devices).Name);
            await Until(() => a.Node.Invite?.Code == code, "standing invite is back");
            a.Remove(a.Node.Devices[0].Id);
            a.Dispose();

            a = Open("a");
            port = a.Node.UdpPort;
            Assert.Empty(a.Node.Devices);
            await Task.Delay(500);
            Assert.Null(a.Node.Invite);
            b = Open("b");
            b.SetAddress($"127.0.0.1:{port}");
            await Until(() => b.EvictedFrom == "방" && b.Node.Room is null, "b is told after all restarts");
            b.Dispose();
            b = Open("b");
            Assert.Null(b.Node.Room);
            b.Dispose();
            a.Dispose();
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public async Task Nobody_can_sit_in_between_with_the_room_key()
    {
        // C has the room key and passes B's signed hello on to A, over its own connections to both.
        var room = Room.Create("r");
        var (b, evil) = (Primitives.NewIdentity(), Primitives.NewIdentity());
        HelloMessage Hello(byte[] key) => new(Guid.NewGuid(), Guid.NewGuid(), "x", "test", key);
        var hello = Hello(b.Public);

        var (b1, c1) = await Pair();
        var bSide = PeerLink.OpenAsync(b1, [room], hello, b.Secret, true, Options, default);
        var (toB, _) = await SecureChannel.OpenMemberAsync(c1, [room], false, default);
        var stolen = (await toB.ReceiveAsync(default)).Body.ToArray();

        var (c2, a2) = await Pair();
        var aSide = PeerLink.OpenAsync(a2, [room], Hello(evil.Public), evil.Secret, false, Options, default);
        var (toA, _) = await SecureChannel.OpenMemberAsync(c2, [room], true, default);
        await toA.SendAsync(FrameType.Hello, stolen, default);
        await Assert.ThrowsAsync<InvalidDataException>(() => aSide);
        toB.Dispose();
        await Assert.ThrowsAnyAsync<Exception>(() => bSide);
    }

    static async Task<(Socket, Socket)> Pair()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var dial = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await dial.ConnectAsync(listener.LocalEndpoint);
        return (dial, await listener.AcceptSocketAsync());
    }

    [Fact]
    public void Invite_code_forgives_typing()
    {
        Assert.Equal("01101234", InviteCode.Normalize(" oIl0-1234 "));
        Assert.Equal("0110-1234", InviteCode.Format("01101234"));
        Assert.Equal("0110-1234-5678", InviteCode.Format("011012345678"));
        Assert.True(InviteCode.IsComplete(InviteCode.Format(InviteCode.New(12)).ToLowerInvariant()));
        Assert.False(InviteCode.IsComplete("ABC"));
    }

    [Fact]
    public void Addresses_are_parsed_strictly()
    {
        Assert.Equal(47810, ClipNode.ParseAddress("192.168.0.5")!.Port);
        Assert.Equal(5000, ClipNode.ParseAddress(" 192.168.0.5:5000 ")!.Port);
        Assert.Null(ClipNode.ParseAddress("192"));
        Assert.Null(ClipNode.ParseAddress(""));
        Assert.Null(ClipNode.ParseAddress("hello"));
    }

    [Fact]
    public void State_survives_a_restart_and_a_broken_file()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "state.json");
            var store = new StateStore(path);
            var state = store.Load() with { Room = Room.Create("방"), Address = "10.0.0.2" };
            store.Save(state);
            var back = new StateStore(path).Load();
            Assert.Equal(state.DeviceId, back.DeviceId);
            Assert.Equal(state.Room!.Key, back.Room!.Key);
            Assert.Equal("방", back.Room.Name);
            File.WriteAllText(path, "{oops");
            Assert.Null(store.Load().Room);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void Preview_is_one_short_line()
    {
        Assert.Equal("a b", ClipContent.FromText(" a\n\n b ").Preview());
        Assert.Equal("(공백)", ClipContent.FromText("  \n").Preview());
        Assert.Equal(11, ClipContent.FromText(new string('가', 500)).Preview(10).Length);
    }
}
