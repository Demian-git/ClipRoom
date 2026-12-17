using System.Net.Sockets;
using System.Text.Json;

namespace ClipRoom.Core;

/// <summary>A verified connection to one other member.</summary>
sealed class PeerLink : IDisposable
{
    static readonly TimeSpan PingEvery = TimeSpan.FromSeconds(10);
    static readonly TimeSpan SilenceLimit = TimeSpan.FromSeconds(30);

    readonly SecureChannel channel;
    readonly CancellationTokenSource stop = new();
    readonly SemaphoreSlim wake = new(0, 1);
    Clip? outgoing;
    long lastHeard = Environment.TickCount64;

    public HelloMessage Peer { get; }
    /// <summary>The room whose key opened this connection.</summary>
    public Room Room { get; }
    public bool Dialed { get; }
    public long OpenedAt { get; } = Environment.TickCount64;

    public event Action<PeerLink, Clip>? ClipArrived;
    public event Action<PeerLink>? Closed;
    /// <summary>The other side left for good.</summary>
    public event Action<PeerLink>? PeerLeft;
    /// <summary>The room has a new key.</summary>
    public event Action<PeerLink, MoveMessage>? Moved;
    /// <summary>This device was removed from the room.</summary>
    public event Action<PeerLink>? Removed;

    PeerLink(SecureChannel channel, Room room, HelloMessage peer, bool dialed)
    {
        Room = room;
        this.channel = channel;
        Peer = peer;
        Dialed = dialed;
    }

    /// <summary>
    /// Proves the room key both ways, then says hello. The hello is signed by the device over the fresh keys of this
    /// connection, so another holder of the room key can neither pretend to be that device nor sit in between.
    /// </summary>
    public static async Task<PeerLink> OpenAsync(Socket socket, IReadOnlyList<Room> rooms, HelloMessage me, byte[] secret, bool dialed, CancellationToken ct)
    {
        SecureChannel? channel = null;
        try
        {
            (channel, var room) = await SecureChannel.OpenMemberAsync(socket, rooms, dialed, ct);
            var signed = me with { Signature = Primitives.Sign(secret, ToSign(channel, me.Device, dialed)) };
            await channel.SendAsync(FrameType.Hello, JsonSerializer.SerializeToUtf8Bytes(signed, Json.Default.HelloMessage), ct);
            var (type, body) = await channel.ReceiveAsync(ct);
            var peer = type == FrameType.Hello ? JsonSerializer.Deserialize(body.Span, Json.Default.HelloMessage) : null;
            if (peer is not { PublicKey: { } key, Signature: { } signature }) throw new InvalidDataException("Expected a hello.");
            if (!Primitives.Verify(key, ToSign(channel, peer.Device, !dialed), signature)) throw new InvalidDataException("Not the device it claims to be.");
            return new PeerLink(channel, room!, peer, dialed);
        }
        catch
        {
            channel?.Dispose();
            socket.Dispose();
            throw;
        }
    }

    static byte[] ToSign(SecureChannel channel, Guid device, bool dialed) =>
        [.. "cliproom device"u8, dialed ? (byte)1 : (byte)2, .. device.ToByteArray(bigEndian: true), .. channel.Transcript];

    public void Start()
    {
        _ = Task.Run(() => Run(ReceiveLoop));
        _ = Task.Run(() => Run(SendLoop));
        _ = Task.Run(() => Run(PingLoop));
    }

    /// <summary>Only the newest clip matters: a new one replaces whatever is still being sent.</summary>
    public void Send(Clip clip)
    {
        Volatile.Write(ref outgoing, clip);
        lock (wake) if (wake.CurrentCount == 0) wake.Release();
    }

    /// <summary>One last message. The other side hangs up once it has read it; hanging up first could lose it.</summary>
    public async Task FinishAsync(byte type, byte[]? body = null)
    {
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
            limit.CancelAfter(1500);
            await channel.SendAsync(type, body, limit.Token);
            await Task.Delay(Timeout.Infinite, limit.Token);
        }
        catch { /* closed by the other side, or it does not answer */ }
        Close();
    }

    async Task Run(Func<CancellationToken, Task> loop)
    {
        try { await loop(stop.Token); }
        catch { /* any failure ends the link; discovery opens a new one */ }
        Close();
    }

    async Task SendLoop(CancellationToken ct)
    {
        while (true)
        {
            await wake.WaitAsync(ct);
            while (Interlocked.Exchange(ref outgoing, null) is { } clip)
            {
                var data = clip.Content.Data;
                var start = new ClipStartMessage(clip.Stamp.Time, clip.Stamp.Origin, clip.OriginName, clip.Content.Kind, data.Length);
                await channel.SendAsync(FrameType.ClipStart, JsonSerializer.SerializeToUtf8Bytes(start, Json.Default.ClipStartMessage), ct);
                const int chunk = SecureChannel.MaxPlain - 1;
                for (var at = 0; at < data.Length && Volatile.Read(ref outgoing) is null; at += chunk)
                    await channel.SendAsync(FrameType.ClipData, data.AsMemory(at, Math.Min(chunk, data.Length - at)), ct);
            }
        }
    }

    async Task ReceiveLoop(CancellationToken ct)
    {
        ClipStartMessage? start = null;
        var data = new MemoryStream();
        while (true)
        {
            var (type, body) = await channel.ReceiveAsync(ct);
            Volatile.Write(ref lastHeard, Environment.TickCount64);
            switch (type)
            {
                case FrameType.ClipStart:
                    start = JsonSerializer.Deserialize(body.Span, Json.Default.ClipStartMessage);
                    if (start is null || start.Size is < 1 or > ClipContent.MaxBytes || !Enum.IsDefined(start.Kind))
                        throw new InvalidDataException("Bad clip header.");
                    data = new MemoryStream();
                    break;
                case FrameType.ClipData:
                    if (start is null || data.Length + body.Length > start.Size) throw new InvalidDataException("Clip data out of place.");
                    data.Write(body.Span);
                    if (data.Length == start.Size)
                    {
                        ClipArrived?.Invoke(this, new Clip(new ClipStamp(start.Time, start.Origin), start.OriginName,
                            new ClipContent(start.Kind, data.ToArray()), DateTimeOffset.Now));
                        start = null;
                        data = new MemoryStream();
                    }
                    break;
                case FrameType.Move:
                    if (JsonSerializer.Deserialize(body.Span, Json.Default.MoveMessage) is { } move) Moved?.Invoke(this, move);
                    return;
                case FrameType.Removed:
                    Removed?.Invoke(this);
                    return;
                case FrameType.Left:
                    PeerLeft?.Invoke(this);
                    return;
                case FrameType.Bye:
                    return;
            }
        }
    }

    async Task PingLoop(CancellationToken ct)
    {
        while (true)
        {
            await Task.Delay(PingEvery, ct);
            if (Environment.TickCount64 - Volatile.Read(ref lastHeard) > SilenceLimit.TotalMilliseconds) return;
            await channel.SendAsync(FrameType.Ping, default, ct);
        }
    }

    int closed;

    void Close()
    {
        if (Interlocked.Exchange(ref closed, 1) != 0) return;
        stop.Cancel();
        channel.Dispose();
        Closed?.Invoke(this);
    }

    public void Dispose() => Close();
}
