using System.Net;
using System.Security.Cryptography;
using ClipRoom.Core;
using Xunit;

namespace ClipRoom.Tests;

public sealed partial class NodeTests
{
    [Fact]
    public void Both_device_signatures_are_required()
    {
        var (secret, key) = DeviceIdentity.Create();
        var input = RandomNumberGenerator.GetBytes(48);
        var signature = DeviceIdentity.Sign(secret, key, input);
        Assert.Equal(2592 + 97, key.Length);
        Assert.Equal(4627 + 96, signature.Length);
        Assert.True(DeviceIdentity.Verify(key, input, signature));
        Assert.False(DeviceIdentity.Verify(key, input, signature[..4627]));
        Assert.False(DeviceIdentity.Verify(key, input, signature[4627..]));
        foreach (var index in new[] { 0, 4627 })
        {
            var changed = signature.ToArray();
            changed[index] ^= 1;
            Assert.False(DeviceIdentity.Verify(key, input, changed));
        }
    }

    [Fact]
    public void Ephemeral_P384_and_ML_KEM_1024_agree()
    {
        using var a = new EphemeralKey();
        using var b = new EphemeralKey();
        byte[] x = new byte[97], y = new byte[97];
        a.WritePublic(x);
        b.WritePublic(y);
        Assert.Equal(48, a.Agree(y).Length);
        Assert.Equal(a.Agree(y), b.Agree(x));
        byte[] offer = new byte[1568], reply = new byte[1568], left = new byte[32], right = new byte[32];
        a.Offer(offer);
        EphemeralKey.Answer(offer, reply, right);
        a.Finish(reply, left);
        Assert.NotEqual(new byte[32], left);
        Assert.Equal(left, right);
    }

    [Fact]
    public async Task Old_protocol_is_rejected_before_invitation_or_member_exchange()
    {
        var (client, server) = await Pair();
        using (client)
        using (server)
        using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
        {
            await client.SendAsync("CLR2\x01"u8.ToArray());
            await Assert.ThrowsAsync<InvalidDataException>(() => SecureChannel.WantsInviteAsync(server, timeout.Token));
        }
    }

    [Fact]
    public void Legacy_proof_is_bound_to_the_new_pair_and_cannot_replace_a_new_pin()
    {
        using var old = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var id = Guid.NewGuid();
        var known = new KnownDevice(id, "a", "test", old.ExportSubjectPublicKeyInfo());
        var membership = Membership.Of(Room.Create("room")) with { Known = [known] };
        var key = DeviceIdentity.Create().Public;
        HelloMessage hello = new(id, Guid.NewGuid(), "a", "test", key);
        Assert.Null(membership.Meet(hello));
        hello = hello with { Upgrade = DeviceIdentity.Upgrade(old.ExportPkcs8PrivateKey(), id, key) };
        var next = membership.Meet(hello)!;
        Assert.Equal(DeviceIdentity.Pin(key), next.Find(id)!.PublicKey);
        var other = DeviceIdentity.Create().Public;
        Assert.Null(membership.Meet(hello with { PublicKey = other }));
        Assert.Null(next.Meet(hello with { PublicKey = other, Upgrade = DeviceIdentity.Upgrade(old.ExportPkcs8PrivateKey(), id, other) }));
    }

    [Fact]
    public async Task Two_saved_v2_devices_reconnect_and_keep_their_v3_pins_after_restart()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var room = Room.Create("방");
            SavedState Legacy(string name)
            {
                using var old = ECDsa.Create(ECCurve.NamedCurves.nistP256);
                return new SavedState { DeviceName = name, Room = room, Secret = old.ExportPkcs8PrivateKey(), PublicKey = old.ExportSubjectPublicKeyInfo() };
            }
            var a = Legacy("a");
            var b = Legacy("b");
            string FileOf(SavedState s) => Path.Combine(dir.FullName, s.DeviceName!);
            void Save(SavedState s, SavedState peer) => new StateStore(FileOf(s)).Save(s with
            {
                Known = [new KnownDevice(peer.DeviceId, peer.DeviceName!, "test", peer.PublicKey!)]
            });
            Save(a, b);
            Save(b, a);
            ClipSession Open(SavedState s) => new(FileOf(s), "test", s.DeviceName!, o => o with
            {
                UdpPort = 0, TcpPort = 0, Broadcast = false, Bind = IPAddress.Loopback, BeaconEvery = TimeSpan.FromMilliseconds(200)
            });
            async Task Connect()
            {
                using var first = Open(a);
                using var second = Open(b);
                second.SetAddress($"127.0.0.1:{first.Node.UdpPort}");
                await Until(() => first.Node.Members.Count == 1 && second.Node.Members.Count == 1, "connected");
                await Until(() => new StateStore(FileOf(a)).Load().Known.Single().PublicKey.Length == 48, "pin saved");
            }
            await Connect();
            var migrated = new StateStore(FileOf(a)).Load();
            Assert.Equal(a.DeviceId, migrated.DeviceId);
            Assert.Equal(room.Key, migrated.Room!.Key);
            Assert.NotNull(migrated.Upgrade);
            Assert.Equal(DeviceIdentity.Pin(new StateStore(FileOf(b)).Load().PublicKey!), migrated.Known.Single().PublicKey);
            await Connect();
            Assert.Equal(migrated.PublicKey, new StateStore(FileOf(a)).Load().PublicKey);
        }
        finally { dir.Delete(true); }
    }
}
