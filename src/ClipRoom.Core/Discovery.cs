using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;

namespace ClipRoom.Core;

/// <summary>Sends and receives packets on one UDP port.</summary>
sealed class Discovery : IDisposable
{
    readonly Socket socket;
    readonly int port;
    readonly bool broadcast;
    readonly CancellationTokenSource stop = new();

    public event Action<Packet, IPEndPoint>? Received;
    /// <summary>A ClipRoom that speaks another version, and so cannot be reached.</summary>
    public event Action? OtherVersion;

    public Discovery(IPAddress bind, int port, bool broadcast)
    {
        this.broadcast = broadcast;
        socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { EnableBroadcast = true };
        socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        if (OperatingSystem.IsWindows())
        {
            // SIO_UDP_CONNRESET off: otherwise one unreachable peer makes the next receive fail.
            const int connReset = unchecked((int)0x9800000C);
            try { socket.IOControl(connReset, [0, 0, 0, 0], null); } catch (SocketException) { }
        }
        socket.Bind(new IPEndPoint(bind, port));
        this.port = ((IPEndPoint)socket.LocalEndPoint!).Port;
    }

    public int Port => port;

    public void Start() => _ = Task.Run(ReceiveLoop);

    async Task ReceiveLoop()
    {
        var buffer = new byte[2048];
        while (!stop.IsCancellationRequested)
        {
            try
            {
                var got = await socket.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), stop.Token);
                var packet = JsonSerializer.Deserialize(buffer.AsSpan(0, got.ReceivedBytes), Json.Default.Packet);
                if (packet is { App: Packet.AppId })
                    Received?.Invoke(packet, (IPEndPoint)got.RemoteEndPoint);
                else if (packet?.App?.StartsWith("cliproom/", StringComparison.Ordinal) == true)
                    OtherVersion?.Invoke();
            }
            catch (JsonException) { /* someone else's packet */ }
            // Whatever else goes wrong, also in what is done with a packet: a device that stops listening here is not found again.
            catch (Exception) when (!stop.IsCancellationRequested) { try { await Task.Delay(500, stop.Token); } catch { return; } }
            catch (Exception) { return; }
        }
    }

    public void Broadcast(Packet packet)
    {
        if (!broadcast) return;
        var data = JsonSerializer.SerializeToUtf8Bytes(packet, Json.Default.Packet);
        foreach (var address in BroadcastAddresses()) Send(data, new IPEndPoint(address, port));
    }

    public void SendTo(Packet packet, IPEndPoint to) =>
        Send(JsonSerializer.SerializeToUtf8Bytes(packet, Json.Default.Packet), to);

    void Send(byte[] data, IPEndPoint to)
    {
        try { socket.SendTo(data, to); }
        catch (SocketException) { /* no network right now: the next beacon tries again */ }
        catch (ObjectDisposedException) { }
    }

    /// <summary>To every other address of each local network that is not too large; slowly, not to flood the Wi-Fi.</summary>
    public void SendToNeighbours(IReadOnlyList<Packet> packets, CancellationToken ct)
    {
        var data = packets.Select(p => JsonSerializer.SerializeToUtf8Bytes(p, Json.Default.Packet)).ToArray();
        var sent = 0;
        foreach (var to in Neighbours())
        {
            if (ct.IsCancellationRequested) return;
            foreach (var d in data) Send(d, new IPEndPoint(to, port));
            if (++sent % 32 == 0) Thread.Sleep(5);
        }
    }

    static IEnumerable<IPAddress> Neighbours()
    {
        List<(uint Self, uint Net, int Prefix)> nets = [];
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                foreach (var a in nic.GetIPProperties().UnicastAddresses)
                {
                    // Up to 1022 addresses; larger networks are not homes.
                    if (a.Address.AddressFamily != AddressFamily.InterNetwork || a.PrefixLength is < 22 or > 30) continue;
                    var self = BitConverter.ToUInt32(a.Address.GetAddressBytes().Reverse().ToArray());
                    var mask = uint.MaxValue << (32 - a.PrefixLength);
                    nets.Add((self, self & mask, a.PrefixLength));
                }
            }
        }
        catch (Exception e) when (e is NetworkInformationException or PlatformNotSupportedException or UnauthorizedAccessException) { }
        foreach (var (self, net, prefix) in nets)
            for (uint host = 1; host < (1u << (32 - prefix)) - 1; host++)
                if (net + host != self) yield return new IPAddress(BitConverter.GetBytes(net + host).Reverse().ToArray());
    }

    /// <summary>Every network this device is on: the global broadcast address alone only reaches one of them.</summary>
    static HashSet<IPAddress> BroadcastAddresses()
    {
        var found = new HashSet<IPAddress> { IPAddress.Broadcast };
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                foreach (var a in nic.GetIPProperties().UnicastAddresses)
                {
                    if (a.Address.AddressFamily != AddressFamily.InterNetwork || a.PrefixLength is < 8 or > 30) continue;
                    var bytes = a.Address.GetAddressBytes();
                    var mask = uint.MaxValue << (32 - a.PrefixLength);
                    for (var i = 0; i < 4; i++) bytes[i] |= (byte)(~mask >> (24 - 8 * i));
                    found.Add(new IPAddress(bytes));
                }
            }
        }
        catch (Exception e) when (e is NetworkInformationException or PlatformNotSupportedException or UnauthorizedAccessException) { }
        return found;
    }

    /// <summary>The addresses this device has right now; empty when the system does not say.</summary>
    public static HashSet<IPAddress> OwnAddresses()
    {
        var found = new HashSet<IPAddress>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
                if (nic.OperationalStatus == OperationalStatus.Up)
                    foreach (var a in nic.GetIPProperties().UnicastAddresses) found.Add(a.Address);
        }
        catch (Exception e) when (e is NetworkInformationException or PlatformNotSupportedException or UnauthorizedAccessException) { return []; }
        return found;
    }

    /// <summary>The address to show to the user, for joining by hand.</summary>
    public static string? LocalAddress()
    {
        try
        {
            // No packet is sent: this only asks the system which address it would use.
            using var probe = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            probe.Connect(new IPEndPoint(new IPAddress([192, 0, 2, 1]), 9));
            return ((IPEndPoint)probe.LocalEndPoint!).Address.ToString();
        }
        catch (SocketException) { return null; }
    }

    public void Dispose()
    {
        stop.Cancel();
        socket.Dispose();
    }
}
