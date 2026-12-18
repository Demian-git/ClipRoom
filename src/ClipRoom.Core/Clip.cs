using System.Security.Cryptography;
using System.Text;

namespace ClipRoom.Core;

public enum ClipKind { Text, Image }

/// <summary>What was copied. Text is UTF-8 with LF line ends, images are PNG or (photos) JPEG.</summary>
public sealed class ClipContent
{
    public const int MaxBytes = 32 * 1024 * 1024;

    public ClipKind Kind { get; }
    public byte[] Data { get; }
    internal byte[] Hash { get; }

    public ClipContent(ClipKind kind, byte[] data)
    {
        Kind = kind;
        Data = data;
        Hash = SHA256.HashData(data);
    }

    public static ClipContent FromText(string text) =>
        new(ClipKind.Text, Encoding.UTF8.GetBytes(text.Replace("\r\n", "\n")));

    /// <param name="file">A PNG or JPEG file.</param>
    public static ClipContent FromImage(byte[] file) => new(ClipKind.Image, file);

    public bool IsJpeg => Kind == ClipKind.Image && Data.AsSpan().StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF]);

    public string Text => Kind == ClipKind.Text ? Encoding.UTF8.GetString(Data) : "";

    /// <summary>One short line for lists.</summary>
    public string Preview(int max = 120)
    {
        if (Kind == ClipKind.Image) return $"이미지 · {FormatSize(Data.Length)}";
        // Only the start is decoded: a clip can be many megabytes.
        var head = Encoding.UTF8.GetString(Data, 0, Math.Min(Data.Length, max * 8));
        var line = string.Join(' ', head.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (line.Length == 0) return "(공백)";
        if (line.Length <= max) return line;
        var cut = char.IsHighSurrogate(line[max - 1]) ? max - 1 : max;
        return line[..cut] + "…";
    }

    public bool SameAs(ClipContent other) => Kind == other.Kind && Hash.AsSpan().SequenceEqual(other.Hash);

    public static string FormatSize(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0} KB",
        < 1024L * 1024 * 1024 => $"{bytes / 1024.0 / 1024.0:0.0} MB",
        _ => $"{bytes / 1024.0 / 1024.0 / 1024.0:0.00} GB",
    };
}

/// <summary>
/// Orders copies across devices: the latest wins, and the origin breaks a tie, so every device
/// settles on the same clip. Time is a hybrid clock (never behind anything already seen).
/// </summary>
public readonly record struct ClipStamp(long Time, Guid Origin) : IComparable<ClipStamp>
{
    public int CompareTo(ClipStamp other)
    {
        var byTime = Time.CompareTo(other.Time);
        return byTime != 0 ? byTime : Origin.CompareTo(other.Origin);
    }
}

public sealed record Clip(ClipStamp Stamp, string OriginName, ClipContent Content, DateTimeOffset At);
