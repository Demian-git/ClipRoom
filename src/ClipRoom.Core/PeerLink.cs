using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace ClipRoom.Core;

/// <summary>A verified connection to one other member.</summary>
sealed class PeerLink : IDisposable
{
    readonly SecureChannel channel;
    readonly NodeOptions options;
    readonly CancellationTokenSource stop = new();
    readonly SemaphoreSlim wake = new(0, 1);
    /// <summary>What is still to be sent, oldest first; also the lock for it.</summary>
    readonly List<(Clip Clip, bool Keep)> outgoing = [];
    const int MostKept = 30;
    long lastHeard = Environment.TickCount64;

    public HelloMessage Peer { get; }
    /// <summary>The room whose key opened this connection.</summary>
    public Room Room { get; }
    public bool Dialed { get; }
    public Place Place { get; }
    /// <summary>The devices the other side says it is connected to. Guarded by the lock of the node.</summary>
    public IReadOnlyDictionary<Guid, Place> Told { get; set; } = new Dictionary<Guid, Place>();
    public long OpenedAt { get; } = Environment.TickCount64;

    public event Action<PeerLink, Clip>? ClipArrived;
    public event Action<PeerLink>? Closed;
    /// <summary>The other side left for good.</summary>
    public event Action<PeerLink>? PeerLeft;
    /// <summary>The room has a new key.</summary>
    public event Action<PeerLink, MoveMessage>? Moved;
    /// <summary>The other side says who else it is connected to.</summary>
    public event Action<PeerLink, PeersMessage>? PeersTold;
    /// <summary>This device was removed from the room.</summary>
    public event Action<PeerLink>? Removed;
    /// <summary>The other side starts sending files: where they go, or null to refuse them.</summary>
    public Func<PeerLink, FileBeginMessage, Transfer?>? IncomingFiles { get; set; }
    public Func<Transfer, string, long, ISavedFile>? SaveFile { get; set; }

    PeerLink(SecureChannel channel, Room room, HelloMessage peer, bool dialed, IPAddress ip, NodeOptions options)
    {
        this.options = options;
        Place = Place.Of(ip, peer.Udp, peer.Tcp);
        Room = room;
        this.channel = channel;
        Peer = peer;
        Dialed = dialed;
    }

    /// <summary>
    /// Proves the room key both ways, then says hello. The hello is signed by the device over the fresh keys of this
    /// connection, so another holder of the room key can neither pretend to be that device nor sit in between.
    /// </summary>
    public static async Task<PeerLink> OpenAsync(Socket socket, IReadOnlyList<Room> rooms, HelloMessage me, byte[] secret, bool dialed, NodeOptions options, CancellationToken ct)
    {
        SecureChannel? channel = null;
        try
        {
            var ip = ((IPEndPoint)socket.RemoteEndPoint!).Address;
            (channel, var room) = await SecureChannel.OpenMemberAsync(socket, rooms, dialed, ct);
            var signed = me with { Signature = Primitives.Sign(secret, ToSign(channel, me.Device, dialed)) };
            await channel.SendAsync(FrameType.Hello, JsonSerializer.SerializeToUtf8Bytes(signed, Json.Default.HelloMessage), ct);
            var (type, body) = await channel.ReceiveAsync(ct);
            var peer = type == FrameType.Hello ? JsonSerializer.Deserialize(body.Span, Json.Default.HelloMessage) : null;
            if (peer is not { PublicKey: { } key, Signature: { } signature }) throw new InvalidDataException("Expected a hello.");
            if (!Primitives.Verify(key, ToSign(channel, peer.Device, !dialed), signature)) throw new InvalidDataException("Not the device it claims to be.");
            return new PeerLink(channel, room!, peer, dialed, ip, options);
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
        if (!options.Asleep) _ = Task.Run(() => Run(PingLoop));
        _ = Task.Run(() => Run(FileLoop));
    }

    /// <summary>Only the newest clip matters: a new one replaces whatever is still being sent.</summary>
    /// <param name="keep">Not this one: photos taken one after another all arrive, in their order.</param>
    public void Send(Clip clip, bool keep = false)
    {
        lock (outgoing)
        {
            outgoing.RemoveAll(o => !o.Keep);
            if (outgoing.Count >= MostKept) outgoing.RemoveAt(0);
            outgoing.Add((clip, keep));
        }
        lock (wake) if (wake.CurrentCount == 0) wake.Release();
    }

    byte[]? peersToTell;

    /// <summary>Only the newest list is sent.</summary>
    public void Tell(PeersMessage peers)
    {
        Volatile.Write(ref peersToTell, JsonSerializer.SerializeToUtf8Bytes(peers, Json.Default.PeersMessage));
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
            if (Interlocked.Exchange(ref peersToTell, null) is { } peers) await channel.SendAsync(FrameType.Peers, peers, ct);
            while (Next() is var (clip, keep))
            {
                var data = clip.Content.Data;
                var start = new ClipStartMessage(clip.Stamp.Time, clip.Stamp.Origin, clip.OriginName, clip.Content.Kind, data.Length);
                await channel.SendAsync(FrameType.ClipStart, JsonSerializer.SerializeToUtf8Bytes(start, Json.Default.ClipStartMessage), ct);
                const int chunk = SecureChannel.MaxPlain - 1;
                for (var at = 0; at < data.Length && (keep || !More()); at += chunk)
                    await channel.SendAsync(FrameType.ClipData, data.AsMemory(at, Math.Min(chunk, data.Length - at)), ct);
            }
        }
    }

    (Clip Clip, bool Keep)? Next()
    {
        lock (outgoing)
        {
            if (outgoing.Count == 0) return null;
            var next = outgoing[0];
            outgoing.RemoveAt(0);
            return next;
        }
    }

    bool More() { lock (outgoing) return outgoing.Count > 0; }

    async Task ReceiveLoop(CancellationToken ct)
    {
        try { await Receive(ct); }
        // Only this loop touches what is being received.
        finally { StopReceiving(TransferState.Failed, "연결이 끊겼습니다"); }
    }

    async Task Receive(CancellationToken ct)
    {
        ClipStartMessage? start = null;
        var data = new MemoryStream();
        while (true)
        {
            var (type, body) = await channel.ReceiveAsync(ct);
            Volatile.Write(ref lastHeard, Environment.TickCount64);
            if (type is >= FrameType.FileBegin and <= FrameType.FileCancel)
            {
                await OnFileFrame(type, body, ct);
                continue;
            }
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
                case FrameType.Ping:
                    // A phone that sleeps sends no pings of its own: the ones that wake it get an answer, or it would be dropped as gone.
                    await channel.SendAsync(FrameType.Pong, default, ct);
                    break;
                case FrameType.Peers:
                    if (JsonSerializer.Deserialize(body.Span, Json.Default.PeersMessage) is { Peers: not null } peers) PeersTold?.Invoke(this, peers);
                    break;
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
            await Task.Delay(options.PingEvery, ct);
            if (Environment.TickCount64 - Volatile.Read(ref lastHeard) > options.SilenceLimit.TotalMilliseconds) return;
            await channel.SendAsync(FrameType.Ping, default, ct);
        }
    }

    // ---- Files ----

    sealed record Outgoing(Transfer Transfer, IReadOnlyList<OutgoingFile> Files);
    readonly Queue<Outgoing> queued = new();
    readonly SemaphoreSlim filesWaiting = new(0);
    Transfer? sending, receiving;
    /// <summary>Sent whole; done once the other side says it kept them.</summary>
    readonly Dictionary<Guid, Transfer> unconfirmed = [];
    ISavedFile? file;
    long fileLeft;

    /// <summary>One transfer after the other; clips still pass in between, frame by frame.</summary>
    public void Send(Transfer transfer, IReadOnlyList<OutgoingFile> files)
    {
        lock (queued)
        {
            if (Volatile.Read(ref closed) != 0) { transfer.End(TransferState.Failed, "연결이 끊겼습니다"); return; }
            queued.Enqueue(new Outgoing(transfer, files));
        }
        filesWaiting.Release();
    }

    async Task FileLoop(CancellationToken ct)
    {
        var buffer = new byte[SecureChannel.MaxPlain - 1];
        while (true)
        {
            await filesWaiting.WaitAsync(ct);
            Outgoing next;
            lock (queued) next = queued.Dequeue();
            var t = next.Transfer;
            if (t.State != TransferState.Running) continue;
            Volatile.Write(ref sending, t);
            await channel.SendAsync(FrameType.FileBegin, Serialize(new FileBeginMessage(t.Id, t.Name, t.Count, t.Size), Core.Json.Default.FileBeginMessage), ct);
            foreach (var f in next.Files)
            {
                if (t.State != TransferState.Running) break;
                Stream input;
                try { input = f.Open(); }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    t.End(TransferState.Failed, $"{f.Path}을(를) 열지 못했습니다");
                    break;
                }
                await using (input)
                {
                    await channel.SendAsync(FrameType.FileStart, Serialize(new FileStartMessage(f.Path, f.Size), Core.Json.Default.FileStartMessage), ct);
                    for (var left = f.Size; left > 0 && t.State == TransferState.Running;)
                    {
                        int n;
                        try { n = await input.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, left)), ct); }
                        catch (Exception e) when (e is not OperationCanceledException) { n = -1; }
                        if (n <= 0)
                        {
                            t.End(TransferState.Failed, $"{f.Path}을(를) 읽지 못했습니다");
                            break;
                        }
                        await channel.SendAsync(FrameType.FileData, buffer.AsMemory(0, n), ct);
                        left -= n;
                        t.Advance(n);
                    }
                }
            }
            var id = Serialize(new FileIdMessage(t.Id), Core.Json.Default.FileIdMessage);
            if (t.State == TransferState.Running)
            {
                lock (unconfirmed) unconfirmed[t.Id] = t;
                await channel.SendAsync(FrameType.FileEnd, id, ct);
            }
            else await channel.SendAsync(FrameType.FileCancel, id, ct);
            Volatile.Write(ref sending, null);
        }
    }

    static byte[] Serialize<T>(T value, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type) => JsonSerializer.SerializeToUtf8Bytes(value, type);

    /// <summary>Frames of a transfer this side gave up on are skipped until the next one begins.</summary>
    async Task OnFileFrame(byte type, ReadOnlyMemory<byte> body, CancellationToken ct)
    {
        if (receiving is { State: not TransferState.Running }) StopReceiving(null, null);
        switch (type)
        {
            case FrameType.FileBegin:
                StopReceiving(TransferState.Failed, "보낸 쪽이 중간에 다른 전송을 시작했습니다");
                var begin = JsonSerializer.Deserialize(body.Span, Core.Json.Default.FileBeginMessage);
                if (begin is not { Count: > 0 and <= 100_000, Size: >= 0 }) throw new InvalidDataException("Bad file header.");
                receiving = IncomingFiles?.Invoke(this, begin);
                if (receiving is null) await channel.SendAsync(FrameType.FileCancel, Serialize(new FileIdMessage(begin.Id), Core.Json.Default.FileIdMessage), ct);
                else { var id = begin.Id; receiving.CancelRequested += () => _ = SendCancel(id); }
                break;
            case FrameType.FileStart when receiving is { } t:
                var start = JsonSerializer.Deserialize(body.Span, Core.Json.Default.FileStartMessage);
                if (file is not null || start is not { Size: >= 0 } || t.Done + start.Size > t.Size) { Fail("파일 정보가 올바르지 않습니다"); break; }
                try { file = SaveFile!(t, FileNames.Clean(start.Path) ?? "파일", start.Size); }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    Fail("저장하지 못했습니다: " + e.Message);
                    break;
                }
                fileLeft = start.Size;
                if (fileLeft == 0) Keep();
                break;
            case FrameType.FileData when receiving is { } t:
                if (file is null || body.Length > fileLeft) { Fail("파일 내용이 올바르지 않습니다"); break; }
                try { await file.Stream.WriteAsync(body, ct); }
                catch (Exception e) when (e is not OperationCanceledException) { Fail("저장하지 못했습니다: " + e.Message); break; }
                fileLeft -= body.Length;
                t.Advance(body.Length);
                if (fileLeft == 0) Keep();
                break;
            case FrameType.FileEnd when receiving is { } t:
                if (file is not null) { Fail("파일이 덜 왔습니다"); break; }
                StopReceiving(TransferState.Done, null);
                await channel.SendAsync(FrameType.FileEnd, Serialize(new FileIdMessage(t.Id), Core.Json.Default.FileIdMessage), ct);
                break;
            case FrameType.FileEnd:
                // The receipt for one sent from here.
                if (JsonSerializer.Deserialize(body.Span, Core.Json.Default.FileIdMessage) is { } kept && Confirmed(kept.Id) is { } whole)
                    whole.End(TransferState.Done, null);
                break;
            case FrameType.FileCancel:
                var cancel = JsonSerializer.Deserialize(body.Span, Core.Json.Default.FileIdMessage);
                if (receiving is { } r && r.Id == cancel?.Id) StopReceiving(TransferState.Canceled, "보낸 쪽에서 멈췄습니다");
                if (cancel is not null && (Confirmed(cancel.Id) ?? (Volatile.Read(ref sending) is { } s && s.Id == cancel.Id ? s : null)) is { } stopped)
                    stopped.End(TransferState.Canceled, "받는 쪽에서 받지 않았습니다");
                break;
        }

        void Keep()
        {
            try
            {
                var at = file!.Commit();
                receiving!.Keep(at);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                Fail("저장하지 못했습니다: " + e.Message);
                return;
            }
            file.Dispose();
            file = null;
        }

        void Fail(string problem)
        {
            var id = receiving!.Id;
            StopReceiving(TransferState.Failed, problem);
            _ = SendCancel(id);
        }
    }

    Transfer? Confirmed(Guid id)
    {
        lock (unconfirmed) return unconfirmed.Remove(id, out var t) ? t : null;
    }

    void StopReceiving(TransferState? state, string? problem)
    {
        file?.Dispose();
        file = null;
        if (state is { } s) receiving?.End(s, problem);
        receiving = null;
    }

    async Task SendCancel(Guid id)
    {
        try { await channel.SendAsync(FrameType.FileCancel, Serialize(new FileIdMessage(id), Core.Json.Default.FileIdMessage), stop.Token); }
        catch { /* the link is gone, and with it the transfer */ }
    }

    int closed;

    void Close()
    {
        if (Interlocked.Exchange(ref closed, 1) != 0) return;
        stop.Cancel();
        channel.Dispose();
        List<Transfer> lost;
        lock (queued) { lost = [.. queued.Select(q => q.Transfer)]; queued.Clear(); }
        if (Volatile.Read(ref sending) is { } s) lost.Add(s);
        lock (unconfirmed) { lost.AddRange(unconfirmed.Values); unconfirmed.Clear(); }
        foreach (var t in lost) t.End(TransferState.Failed, "연결이 끊겼습니다");
        Closed?.Invoke(this);
    }

    public void Dispose() => Close();
}
