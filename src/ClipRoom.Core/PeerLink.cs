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
    public bool Dialed { get; }
    public long OpenedAt { get; } = Environment.TickCount64;

    public event Action<PeerLink, Clip>? ClipArrived;
    public event Action<PeerLink>? Closed;

    PeerLink(SecureChannel channel, HelloMessage peer, bool dialed)
    {
        this.channel = channel;
        Peer = peer;
        Dialed = dialed;
    }

    /// <summary>Proves the room key both ways, then says hello.</summary>
    public static async Task<PeerLink> OpenAsync(Socket socket, Room room, HelloMessage me, bool dialed, CancellationToken ct)
    {
        SecureChannel? channel = null;
        try
        {
            channel = await SecureChannel.OpenMemberAsync(socket, room, dialed, ct);
            await channel.SendAsync(FrameType.Hello, JsonSerializer.SerializeToUtf8Bytes(me, Json.Default.HelloMessage), ct);
            var (type, body) = await channel.ReceiveAsync(ct);
            var peer = type == FrameType.Hello ? JsonSerializer.Deserialize(body.Span, Json.Default.HelloMessage) : null;
            return new PeerLink(channel, peer ?? throw new InvalidDataException("Expected a hello."), dialed);
        }
        catch
        {
            channel?.Dispose();
            socket.Dispose();
            throw;
        }
    }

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

    public async Task SayByeAsync()
    {
        try
        {
            using var limit = new CancellationTokenSource(500);
            await channel.SendAsync(FrameType.Bye, default, limit.Token);
        }
        catch { /* leaving anyway */ }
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
                case FrameType.Bye:
                    Close();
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
