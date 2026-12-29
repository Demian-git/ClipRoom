using System.Net.Sockets;
using System.Text;

namespace ClipRoom.Core;

/// <summary>
/// Why devices connected, dropped or did not find each other, in plain words for the person who sends it on.
/// It stays on this device and holds names and local addresses, never keys, codes or what was copied.
/// </summary>
public sealed class ConnectionLog
{
    const int MostLines = 400, MostBytes = 256 * 1024;
    readonly Lock gate = new();
    readonly Queue<string> lines = new();
    readonly Dictionary<string, (string Text, int Again)> last = [];
    readonly string? path;
    long written;

    /// <param name="path">Kept there across restarts; null only for this run.</param>
    public ConnectionLog(string? path = null)
    {
        this.path = path;
        if (path is null) return;
        try
        {
            if (!File.Exists(path)) return;
            foreach (var line in File.ReadLines(path)) Keep(line);
            written = new FileInfo(path).Length;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <param name="about">The same news about the same thing is counted, not repeated: a device that is off is tried for hours.</param>
    public void Add(string text, string? about = null)
    {
        lock (gate)
        {
            if (about is not null)
            {
                if (last.TryGetValue(about, out var before))
                {
                    if (before.Text == text) { last[about] = (text, before.Again + 1); return; }
                    if (before.Again > 0) Write($"{before.Text} (이후 {before.Again}번 더)");
                }
                if (last.Count > 200) last.Clear();
                last[about] = (text, 0);
            }
            Write(text);
        }
    }

    void Write(string text)
    {
        var line = $"{DateTime.Now:MM-dd HH:mm:ss} {text}";
        Keep(line);
        if (path is null) return;
        try
        {
            if (written > MostBytes)
            {
                File.WriteAllLines(path, lines);
                written = new FileInfo(path).Length;
                return;
            }
            File.AppendAllText(path, line + "\n");
            written += Encoding.UTF8.GetByteCount(line) + 1;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* still kept for this run */ }
    }

    void Keep(string line)
    {
        lines.Enqueue(line);
        while (lines.Count > MostLines) lines.Dequeue();
    }

    /// <summary>Oldest first.</summary>
    public override string ToString() { lock (gate) return string.Join('\n', lines); }

    internal static string Explain(Exception e) => e switch
    {
        SocketException s => Explain(s.SocketErrorCode),
        IOException { InnerException: SocketException s } => Explain(s.SocketErrorCode),
        OperationCanceledException => "시간 안에 답이 없음",
        EndOfStreamException => "상대가 연결을 닫음",
        WrongKeyException => "방 열쇠가 다름",
        _ => e.GetType().Name,
    };

    static string Explain(SocketError error) => error switch
    {
        SocketError.TimedOut => "답이 없음 (TimedOut)",
        SocketError.ConnectionRefused => "그 주소에 ClipRoom이 없음 (ConnectionRefused)",
        SocketError.ConnectionReset or SocketError.ConnectionAborted => $"연결이 끊어짐 ({error})",
        SocketError.HostUnreachable or SocketError.NetworkUnreachable or SocketError.HostDown => $"그 주소에 닿지 않음 ({error})",
        _ => error.ToString(),
    };
}
