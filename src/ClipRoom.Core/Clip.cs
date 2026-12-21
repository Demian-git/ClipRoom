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

    /// <summary>The same bytes.</summary>
    public bool Equal(ClipContent other) => Kind == other.Kind && Hash.AsSpan().SequenceEqual(other.Hash);

    public bool SameAs(ClipContent other)
    {
        if (Kind != other.Kind) return false;
        if (Equal(other)) return true;
        // Clipboards save pictures anew (Windows' clipboard history, phone links, the clipboard itself),
        // so the same picture comes back with other bytes: what it looks like decides.
        return Kind == ClipKind.Image && Look() is { } mine && other.Look() is { } theirs && mine.Like(theirs);
    }

    /// <summary>Makes an <see cref="ImageLook"/> of a PNG or JPEG file; set by the app, as decoding is the platform's.</summary>
    public static Func<byte[], ImageLook?>? LookAt { get; set; }

    // One reference, written once whole: another thread sees the look or nothing.
    sealed record Looked(ImageLook? Value);
    Looked? looked;

    /// <summary>Works out the look now, so it is not done later under a lock.</summary>
    internal void Warm()
    {
        if (Kind == ClipKind.Image) Look();
    }

    ImageLook? Look()
    {
        if (looked is { } done) return done.Value;
        ImageLook? look;
        try { look = LookAt?.Invoke(Data); }
        catch (Exception) { look = null; /* a picture that does not decode is only the same by its bytes */ }
        looked = new Looked(look);
        return look;
    }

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

/// <summary>
/// A picture shrunk to a grey square, with its size: enough to know it again after it was saved anew
/// in another format or size, not to tell apart two pictures that look nearly alike.
/// </summary>
/// <param name="Grey">Side × side brightness values, row by row, as if laid on white.</param>
public sealed record ImageLook(int Width, int Height, byte[] Grey)
{
    public const int Side = 16;

    /// <summary>Shrinks pixels, as 0xAARRGGBB with straight alpha, of a picture of the given size.</summary>
    /// <param name="columns">Columns of <paramref name="argb"/>, which may be a smaller copy of the picture.</param>
    public static ImageLook FromPixels(int width, int height, ReadOnlySpan<int> argb, int columns)
    {
        if (columns <= 0 || argb.Length == 0 || argb.Length % columns != 0) throw new ArgumentException("Whole rows are needed.", nameof(argb));
        var rows = argb.Length / columns;
        Span<long> sum = stackalloc long[Side * Side];
        Span<int> count = stackalloc int[Side * Side];
        for (var y = 0; y < rows; y++)
        {
            var cell = (int)((long)y * Side / rows) * Side;
            for (var x = 0; x < columns; x++)
            {
                var at = cell + (int)((long)x * Side / columns);
                sum[at] += Brightness((uint)argb[y * columns + x]);
                count[at]++;
            }
        }
        var grey = new byte[Side * Side];
        for (var i = 0; i < grey.Length; i++)
        {
            if (count[i] > 0) { grey[i] = (byte)(sum[i] / count[i]); continue; }
            // A picture narrower or lower than the square leaves cells empty: they take the pixel under them.
            var p = (uint)argb[(i / Side) * rows / Side * columns + (i % Side) * columns / Side];
            grey[i] = Brightness(p);
        }
        return new ImageLook(width, height, grey);
    }

    static byte Brightness(uint p)
    {
        var alpha = p >> 24;
        var luma = (((p >> 16) & 0xFF) * 299 + ((p >> 8) & 0xFF) * 587 + (p & 0xFF) * 114) / 1000;
        // Windows lays pictures on white for programs that know no transparency.
        return (byte)((luma * alpha + 255 * (255 - alpha)) / 255);
    }

    public bool Like(ImageLook other)
    {
        if (Width <= 0 || Height <= 0 || other.Width <= 0 || other.Height <= 0) return false;
        if (Grey.Length != Side * Side || other.Grey.Length != Side * Side) return false;
        // Scaled down is fine, cropped or stretched is another picture.
        double a = (double)Width / Height, b = (double)other.Width / other.Height;
        if (Math.Abs(a - b) > 0.02 * Math.Max(a, b)) return false;
        long apart = 0;
        var worst = 0;
        for (var i = 0; i < Grey.Length; i++)
        {
            var d = Math.Abs(Grey[i] - other.Grey[i]);
            apart += d;
            worst = Math.Max(worst, d);
        }
        // JPEG and scaling move a few levels; a changed part of the picture moves many in one place.
        return apart <= 4L * Grey.Length && worst <= 40;
    }
}
