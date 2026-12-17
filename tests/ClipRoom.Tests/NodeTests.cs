using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using ClipRoom.Core;
using Xunit;

namespace ClipRoom.Tests;

/// <summary>Real sockets on loopback. Nodes find each other through a typed address, as broadcast does not work there.</summary>
public sealed class NodeTests : IDisposable
{
    readonly List<Device> devices = [];

    sealed class Device : IDisposable
    {
        public readonly ClipNode Node;
        public readonly ConcurrentQueue<Clip> Got = new();
        public readonly Guid Id;

        public Device(string name, Guid? id = null)
        {
            Id = id ?? Guid.NewGuid();
            Node = new ClipNode(new NodeOptions
            {
                DeviceId = Id, DeviceName = name, Platform = "test", UdpPort = 0, TcpPort = 0,
                Broadcast = false, Bind = IPAddress.Loopback, BeaconEvery = TimeSpan.FromMilliseconds(200),
            });
            Node.ClipReceived += Got.Enqueue;
            Node.Start();
        }

        public IPEndPoint Address => new(IPAddress.Loopback, Node.UdpPort);
        public void Dispose() => Node.Dispose();
    }

    Device Add(string name, Device? knows = null, Guid? id = null)
    {
        var d = new Device(name, id);
        if (knows is not null) d.Node.SetAddress(knows.Address);
        devices.Add(d);
        return d;
    }

    public void Dispose() => devices.ForEach(d => d.Dispose());

    static async Task Until(Func<bool> ok, string what, int seconds = 10)
    {
        var end = Environment.TickCount64 + seconds * 1000;
        while (!ok())
        {
            Assert.True(Environment.TickCount64 < end, "Timed out: " + what);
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
            for (var i = 0; i < 10; i++) invite.Failed();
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

        var again = Add("A", id: a.Id);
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
        await udp.SendAsync("{\"app\":\"cliproom/1\",\"type\":\"query\"}"u8.ToArray(), a.Address);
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
            var hello = RandomNumberGenerator.GetBytes(102);
            "CLRM"u8.CopyTo(hello);
            hello[4] = mode;
            using var key = new EphemeralKey();
            key.WritePublic(hello.AsSpan(5));
            await tcp.GetStream().WriteAsync(hello);
            var got = 0;
            try { got = await tcp.GetStream().ReadAsync(new byte[1]).AsTask().WaitAsync(TimeSpan.FromSeconds(7)); } catch (IOException) { }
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

        var again = Add("B", a, b.Id);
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
            foreach (var junk in new[] { "", "{", "null", "[]", "{\"app\":\"cliproom/1\"}", "{\"app\":\"cliproom/1\",\"type\":\"invite\",\"invite\":\"x\"}", "{\"app\":\"cliproom/1\",\"type\":\"room\",\"sealed\":\"AAAA\"}" })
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
        var one = SecureChannel.OpenMemberAsync(dial, room, true, default);
        var two = SecureChannel.OpenMemberAsync(accepted, room, false, default);
        using var x = await one;
        using var y = await two;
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
