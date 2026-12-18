using System.Net;
using System.Security.Cryptography;
using ClipRoom.Core;
using Xunit;

namespace ClipRoom.Tests;

public sealed class FileTests : IDisposable
{
    readonly List<ClipNode> nodes = [];
    readonly string root = Path.Combine(Path.GetTempPath(), "cliproom-files-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        nodes.ForEach(n => n.Dispose());
        try { Directory.Delete(root, recursive: true); } catch (DirectoryNotFoundException) { }
    }

    ClipNode Node(string name, IPEndPoint? knows = null)
    {
        var node = new ClipNode(new NodeOptions
        {
            DeviceId = Guid.NewGuid(), DeviceName = name, Platform = "test", UdpPort = 0, TcpPort = 0,
            Broadcast = false, Bind = IPAddress.Loopback, BeaconEvery = TimeSpan.FromMilliseconds(200),
        });
        var folder = Path.Combine(root, name);
        node.FileSaver = new FolderSaver(() => folder);
        node.GuestArrived += g => node.Answer(g.Id, true);
        if (knows is not null) node.SetAddress(knows);
        node.Start();
        nodes.Add(node);
        return node;
    }

    static async Task Until(Func<bool> ok, string what, int seconds = 15)
    {
        var end = Environment.TickCount64 + seconds * 1000;
        while (!ok())
        {
            Assert.True(Environment.TickCount64 < end, "Timed out: " + what);
            await Task.Delay(20);
        }
    }

    async Task<(ClipNode A, ClipNode B)> Pair()
    {
        var a = Node("A");
        a.Enter(Room.Create("r"));
        var b = Node("B", new IPEndPoint(IPAddress.Loopback, a.UdpPort));
        var invite = await a.InviteAsync();
        await Until(() => b.NearbyRooms.Any(r => r.Invite == invite.Id), "listed");
        var (result, _) = await b.JoinAsync(b.NearbyRooms.First(r => r.Invite == invite.Id), invite.Code);
        Assert.Equal(JoinResult.Joined, result);
        await Until(() => a.Devices.Any(d => d.TakesFiles) && b.Devices.Any(d => d.TakesFiles), "connected");
        return (a, b);
    }

    static OutgoingFile Bytes(string path, byte[] data) => new(path, data.Length, () => new MemoryStream(data));

    [Fact]
    public async Task Files_and_a_folder_arrive_whole_and_in_place()
    {
        var (a, b) = await Pair();
        var big = RandomNumberGenerator.GetBytes(3 * 1024 * 1024 + 17);
        var small = "안녕"u8.ToArray();
        var sent = a.SendFiles(a.Devices.Single().Id,
            [Bytes("사진들/big.bin", big), Bytes("사진들/속/small.txt", small), Bytes("사진들/empty", [])]);
        Assert.NotNull(sent);
        Assert.Equal("사진들", sent.Name);
        await Until(() => sent.State != TransferState.Running && b.Transfers.FirstOrDefault()?.State is TransferState.Done, "sent");
        Assert.Equal(TransferState.Done, sent.State);
        var got = b.Transfers.Single();
        Assert.True(got.Incoming);
        Assert.Equal(3, got.Saved.Count);
        var folder = Path.Combine(root, "B", "사진들");
        Assert.Equal(big, File.ReadAllBytes(Path.Combine(folder, "big.bin")));
        Assert.Equal(small, File.ReadAllBytes(Path.Combine(folder, "속", "small.txt")));
        Assert.Empty(File.ReadAllBytes(Path.Combine(folder, "empty")));

        // The same again: a second folder, nothing overwritten, no pieces left behind.
        var again = a.SendFiles(a.Devices.Single().Id, [Bytes("사진들/big.bin", small)])!;
        await Until(() => b.Transfers.Count == 2 && b.Transfers[0].State == TransferState.Done, "sent again");
        Assert.Equal(small, File.ReadAllBytes(Path.Combine(root, "B", "사진들 (1)", "big.bin")));
        Assert.Equal(big, File.ReadAllBytes(Path.Combine(folder, "big.bin")));
        Assert.Empty(Directory.GetFiles(Path.Combine(root, "B"), "*.cliproom-part", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Names_cannot_escape_the_folder()
    {
        var (a, b) = await Pair();
        var sent = a.SendFiles(a.Devices.Single().Id, [Bytes("../../evil.txt", "x"u8.ToArray()), Bytes("C:\\Windows\\evil2.txt", "y"u8.ToArray()), Bytes("/etc/passwd", "z"u8.ToArray())])!;
        await Until(() => b.Transfers.FirstOrDefault()?.State is TransferState.Done, "sent");
        foreach (var at in b.Transfers.Single().Saved)
            Assert.StartsWith(Path.Combine(root, "B") + Path.DirectorySeparatorChar, Path.GetFullPath(at));
        Assert.False(File.Exists(Path.Combine(root, "evil.txt")));
        Assert.Equal("evil.txt", FileNames.Clean("../../evil.txt"));
        Assert.Equal("C_/Windows/evil2.txt", FileNames.Clean("C:\\Windows\\evil2.txt"));
        Assert.Equal("_CON.txt", FileNames.Clean("CON.txt"));
        Assert.Null(FileNames.Clean("../.."));
        Assert.Equal("a (2).txt", FileNames.Unique("a.txt", n => n is "a.txt" or "a (1).txt"));
    }

    [Fact]
    public async Task Either_side_can_stop_a_transfer_and_the_link_stays()
    {
        var (a, b) = await Pair();
        // Slow, so that there is time to stop it.
        var data = RandomNumberGenerator.GetBytes(64 * 1024 * 1024);
        var sent = a.SendFiles(a.Devices.Single().Id, [new OutgoingFile("big.bin", data.Length, () => new Slow(data))])!;
        await Until(() => b.Transfers.FirstOrDefault()?.Done > 0, "started");
        b.Transfers.Single().Cancel();
        await Until(() => sent.State == TransferState.Canceled, "the sender hears of it");
        // The piece is thrown away once the sender's answer is in.
        await Until(() => Directory.GetFiles(Path.Combine(root, "B"), "*", SearchOption.AllDirectories).Length == 0, "nothing left behind");

        var next = a.SendFiles(a.Devices.Single().Id, [Bytes("ok.txt", "ok"u8.ToArray())])!;
        await Until(() => next.State == TransferState.Done, "the link still works");

        var third = a.SendFiles(a.Devices.Single().Id, [new OutgoingFile("big2.bin", data.Length, () => new Slow(data))])!;
        await Until(() => b.Transfers.FirstOrDefault(t => t.Id == third.Id)?.Done > 0, "started again");
        third.Cancel();
        await Until(() => b.Transfers.First(t => t.Id == third.Id).State == TransferState.Canceled, "the receiver hears of it");
        Assert.Single(Directory.GetFiles(Path.Combine(root, "B"), "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task A_device_that_takes_no_files_refuses_them()
    {
        var (a, b) = await Pair();
        b.FileSaver = null;
        var sent = a.SendFiles(a.Devices.Single().Id, [Bytes("a.txt", "a"u8.ToArray())])!;
        await Until(() => sent.State != TransferState.Running, "refused");
        Assert.Equal(TransferState.Canceled, sent.State);
        Assert.Empty(b.Transfers);
    }

    sealed class Slow(byte[] data) : MemoryStream(data)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            await Task.Delay(5, ct);
            return await base.ReadAsync(buffer, ct);
        }
    }
}
