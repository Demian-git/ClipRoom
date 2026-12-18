using System.Text;

namespace ClipRoom.Core;

/// <summary>One file to send. <paramref name="Path"/> is relative, with '/' between folders: "a.jpg" or "Trip/day 1/a.jpg".</summary>
public sealed record OutgoingFile(string Path, long Size, Func<Stream> Open);

/// <summary>Where received files go. The app decides the folder and how to keep names apart.</summary>
public interface IFileSaver
{
    /// <param name="transfer">Files of one transfer that share a top folder should end up in one folder.</param>
    /// <param name="path">Already cleaned by <see cref="FileNames.Clean"/>.</param>
    ISavedFile Create(Guid transfer, string path, long size);
}

/// <summary>A file being received. Disposing it without <see cref="Commit"/> throws it away.</summary>
public interface ISavedFile : IDisposable
{
    Stream Stream { get; }
    /// <summary>Complete: make it visible under its name. Returns where it is: a path, or a URI on Android.</summary>
    string Commit();
}

public enum TransferState { Running, Done, Failed, Canceled }

/// <summary>Files on their way from or to one other device.</summary>
public sealed class Transfer
{
    readonly Action<Transfer> changed;
    readonly List<string> saved = [];
    long done;
    int canceled;

    internal Transfer(Guid id, Guid peer, string peerName, bool incoming, string name, int count, long size, Action<Transfer> changed)
    {
        (Id, Peer, PeerName, Incoming, Name, Count, Size, this.changed) = (id, peer, peerName, incoming, name, count, size, changed);
    }

    public Guid Id { get; }
    public Guid Peer { get; }
    public string PeerName { get; }
    public bool Incoming { get; }
    /// <summary>The file name, the folder name, or "a.jpg 외 2개".</summary>
    public string Name { get; }
    public int Count { get; }
    public long Size { get; }
    public long Done => Volatile.Read(ref done);
    public TransferState State { get; private set; }
    public string? Problem { get; private set; }
    public DateTimeOffset Started { get; } = DateTimeOffset.Now;
    /// <summary>Where the received files are, in order.</summary>
    public IReadOnlyList<string> Saved { get { lock (saved) return [.. saved]; } }

    public int Percent => Size <= 0 ? (State == TransferState.Done ? 100 : 0) : (int)Math.Min(100, Done * 100 / Size);

    /// <summary>Stops it on both sides. Files already complete stay.</summary>
    public void Cancel()
    {
        if (State != TransferState.Running || Interlocked.Exchange(ref canceled, 1) != 0) return;
        CancelRequested?.Invoke();
        End(TransferState.Canceled, null);
    }

    internal bool IsCanceled => Volatile.Read(ref canceled) != 0;
    internal event Action? CancelRequested;

    internal void Advance(long bytes)
    {
        Interlocked.Add(ref done, bytes);
        changed(this);
    }

    internal void Keep(string location)
    {
        lock (saved) saved.Add(location);
    }

    internal void End(TransferState state, string? problem)
    {
        lock (saved)
        {
            if (State != TransferState.Running) return;
            (State, Problem) = (state, problem);
        }
        changed(this);
    }

    public string Describe() => Count == 1 ? Name : $"{Name} · {Count}개";
}

public static class FileNames
{
    const int MaxPart = 160, MaxDepth = 32;
    static readonly string[] Reserved = ["CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"];

    /// <summary>
    /// A relative path that stays inside the folder it is saved to, on every system: no "..", no drive, no
    /// characters Windows refuses. Null when nothing usable is left.
    /// </summary>
    public static string? Clean(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        var parts = new List<string>();
        foreach (var raw in path.Replace('\\', '/').Split('/'))
        {
            var part = CleanPart(raw);
            if (part is null) continue;
            parts.Add(part);
        }
        if (parts.Count is 0 or > MaxDepth) return null;
        return string.Join('/', parts);
    }

    static string? CleanPart(string raw)
    {
        var text = new StringBuilder(raw.Length);
        foreach (var c in raw.Normalize(NormalizationForm.FormC))
            text.Append(c < 32 || c == 127 || "<>:\"/\\|?*".Contains(c) ? '_' : c);
        // Windows drops trailing dots and spaces, which would turn "..." into "..".
        var part = text.ToString().Trim().TrimEnd('.', ' ');
        if (part.Length == 0 || part.All(c => c == '.')) return null;
        if (part.Length > MaxPart)
        {
            var ext = Path.GetExtension(part);
            part = ext.Length is > 0 and < 16 ? part[..(MaxPart - ext.Length)] + ext : part[..MaxPart];
        }
        var stem = part.Split('.')[0];
        if (Reserved.Contains(stem, StringComparer.OrdinalIgnoreCase)) part = "_" + part;
        return part;
    }

    /// <summary>"a.txt", "a (1).txt", "a (2).txt", …: the first that <paramref name="taken"/> says is free.</summary>
    public static string Unique(string name, Func<string, bool> taken)
    {
        if (!taken(name)) return name;
        var ext = Path.GetExtension(name);
        var stem = ext.Length is > 0 and < 16 && ext.Length < name.Length ? name[..^ext.Length] : name;
        if (stem == name) ext = "";
        for (var i = 1; ; i++)
            if ($"{stem} ({i}){ext}" is var next && !taken(next)) return next;
    }

    /// <summary>The name a transfer shows: one file, one folder, or the first and how many more.</summary>
    public static string NameFor(IReadOnlyList<OutgoingFile> files)
    {
        if (files.Count == 0) return "";
        var tops = files.Select(f => f.Path.Split('/')[0]).Distinct().ToList();
        if (tops.Count == 1) return tops[0];
        return $"{tops[0]} 외 {tops.Count - 1}개";
    }
}

/// <summary>Saves into a folder on disk: the PC, and tests.</summary>
public sealed class FolderSaver(Func<string> folder) : IFileSaver
{
    readonly Dictionary<(Guid, string), string> tops = [];

    public ISavedFile Create(Guid transfer, string path, long size)
    {
        var root = folder();
        Directory.CreateDirectory(root);
        var parts = path.Split('/');
        string target;
        if (parts.Length == 1) target = Path.Combine(root, parts[0]);
        else
        {
            // A folder that already exists gets a new name, so that two sends of "Photos" do not mix.
            string top;
            lock (tops)
                if (!tops.TryGetValue((transfer, parts[0]), out top!))
                {
                    top = FileNames.Unique(parts[0], n => Directory.Exists(Path.Combine(root, n)) || File.Exists(Path.Combine(root, n)));
                    Directory.CreateDirectory(Path.Combine(root, top));
                    tops[(transfer, parts[0])] = top;
                }
            target = Path.Combine([root, top, .. parts[1..]]);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        }
        // The checks above make this impossible; it stays as the last line of defence.
        if (!Path.GetFullPath(target).StartsWith(Path.GetFullPath(root) + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new InvalidDataException("Outside the folder.");
        return new Part(target);
    }

    sealed class Part : ISavedFile
    {
        readonly string target, temporary;
        readonly FileStream stream;
        bool kept;

        public Part(string target)
        {
            this.target = target;
            temporary = Path.Combine(Path.GetDirectoryName(target)!, $".{Guid.NewGuid():N}.cliproom-part");
            stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16);
        }

        public Stream Stream => stream;

        public string Commit()
        {
            stream.Dispose();
            var folder = Path.GetDirectoryName(target)!;
            for (var tries = 0; ; tries++)
            {
                var name = FileNames.Unique(Path.GetFileName(target), n => File.Exists(Path.Combine(folder, n)) || Directory.Exists(Path.Combine(folder, n)));
                var final = Path.Combine(folder, name);
                // Another transfer may take the same name in between; never overwrite.
                try { File.Move(temporary, final, overwrite: false); }
                catch (IOException) when (tries < 5 && File.Exists(final)) { continue; }
                kept = true;
                return final;
            }
        }

        public void Dispose()
        {
            stream.Dispose();
            if (!kept) try { File.Delete(temporary); } catch (IOException) { }
        }
    }
}
