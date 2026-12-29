using System.Buffers.Binary;

namespace ClipRoom.Core;

/// <summary>
/// A connection between two devices that cannot reach each other, carried inside the connections both have to a third.
/// The ends speak the usual protocol over it, with keys of their own, so the one in the middle passes on what it cannot read.
/// Frame body: the other end (16 bytes), the number of the connection (8), what it is (1), then the data.
/// </summary>
sealed class RelayStream(PeerLink via, Guid peer, ulong number, Action<RelayStream> gone) : Stream
{
    public const byte Opens = 1, Data = 2, Taken = 3, End = 4;
    public const int HeadSize = 16 + 8 + 1;
    const int MostData = SecureChannel.MaxPlain - 1 - HeadSize;
    /// <summary>How much may be on its way unread: the one in the middle has to hold it when the far side is slow.</summary>
    public const int Window = 512 * 1024;

    readonly Lock gate = new();
    readonly Queue<ReadOnlyMemory<byte>> arrived = new();
    readonly SemaphoreSlim reading = new(0), writing = new(0);
    int waiting, credit = Window, unreported;
    bool ended;

    public PeerLink Via => via;
    public Guid Peer => peer;
    public ulong Number => number;

    public static byte[] Frame(Guid peer, ulong number, byte what, ReadOnlySpan<byte> data = default)
    {
        var frame = new byte[HeadSize + data.Length];
        peer.TryWriteBytes(frame, bigEndian: true, out _);
        BinaryPrimitives.WriteUInt64BigEndian(frame.AsSpan(16), number);
        frame[24] = what;
        data.CopyTo(frame.AsSpan(HeadSize));
        return frame;
    }

    public static (Guid Peer, ulong Number, byte What) Head(ReadOnlySpan<byte> frame) =>
        (new Guid(frame[..16], bigEndian: true), BinaryPrimitives.ReadUInt64BigEndian(frame[16..]), frame[24]);

    public Task Begin(CancellationToken ct) => via.SendAsync(FrameType.RelayTo, Frame(peer, number, Opens), ct);

    /// <summary>Something came for this end. The data is this stream's from here on.</summary>
    public void Arrived(byte what, ReadOnlyMemory<byte> data)
    {
        lock (gate)
        {
            if (ended) return;
            switch (what)
            {
                case Data when data.Length > 0:
                    // More than was allowed: not somebody who follows the rules.
                    if ((waiting += data.Length) > Window) break;
                    arrived.Enqueue(data);
                    Wake(reading);
                    return;
                case Taken when data.Length == 4:
                    credit = Math.Min(Window, credit + Math.Max(0, BinaryPrimitives.ReadInt32BigEndian(data.Span)));
                    Wake(writing);
                    return;
                case End: break;
                default: return;
            }
        }
        Finish(tell: what != End);
    }

    static void Wake(SemaphoreSlim one) { if (one.CurrentCount == 0) one.Release(); }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        while (true)
        {
            byte[]? report = null;
            var n = 0;
            lock (gate)
            {
                if (arrived.TryDequeue(out var first))
                {
                    n = Math.Min(first.Length, buffer.Length);
                    first.Span[..n].CopyTo(buffer.Span);
                    if (n < first.Length)
                    {
                        // The rest stays in front.
                        ReadOnlyMemory<byte>[] rest = [first[n..], .. arrived];
                        arrived.Clear();
                        foreach (var r in rest) arrived.Enqueue(r);
                    }
                    waiting -= n;
                    unreported += n;
                    if (unreported >= Window / 4)
                    {
                        report = new byte[4];
                        BinaryPrimitives.WriteInt32BigEndian(report, unreported);
                        unreported = 0;
                    }
                }
                else if (ended) return 0;
            }
            if (report is not null) via.Soon(FrameType.RelayTo, Frame(peer, number, Taken, report));
            if (n > 0) return n;
            await reading.WaitAsync(ct);
        }
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default)
    {
        while (data.Length > 0)
        {
            var n = 0;
            lock (gate)
            {
                if (ended) throw new EndOfStreamException();
                n = Math.Min(Math.Min(data.Length, MostData), credit);
                credit -= n;
            }
            if (n == 0) { await writing.WaitAsync(ct); continue; }
            await via.SendAsync(FrameType.RelayTo, Frame(peer, number, Data, data.Span[..n]), ct);
            data = data[n..];
        }
    }

    /// <param name="tell">False when the other end, or the connection that carried this, is gone already.</param>
    public void Finish(bool tell)
    {
        lock (gate)
        {
            if (ended) return;
            ended = true;
            Wake(reading);
            Wake(writing);
        }
        if (tell) via.Soon(FrameType.RelayTo, Frame(peer, number, End));
        gone(this);
    }

    protected override void Dispose(bool disposing) { if (disposing) Finish(tell: true); base.Dispose(disposing); }

    public override bool CanRead => true;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
