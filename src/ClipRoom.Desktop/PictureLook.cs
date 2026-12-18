using ClipRoom.Core;
using SkiaSharp;

namespace ClipRoom.Desktop;

/// <summary>Makes <see cref="ImageLook"/>s, so a picture saved anew by another program is not sent again.</summary>
static class PictureLook
{
    public static ImageLook? Of(byte[] file)
    {
        using var codec = SKCodec.Create(new SKMemoryStream(file));
        if (codec is null || (long)codec.Info.Width * codec.Info.Height > 100_000_000) return null;
        var (width, height) = (codec.Info.Width, codec.Info.Height);
        // JPEG decodes at an eighth for nothing; the look needs only a few pixels.
        var size = codec.GetScaledDimensions(Math.Min(1f, 256f / Math.Max(width, height)));
        var info = new SKImageInfo(size.Width, size.Height, SKColorType.Bgra8888, SKAlphaType.Unpremul);
        using var bitmap = new SKBitmap(info);
        var result = codec.GetPixels(info, bitmap.GetPixels());
        if (result is not (SKCodecResult.Success or SKCodecResult.IncompleteInput))
        {
            // Not every format decodes scaled: then whole.
            using var whole = SKBitmap.Decode(codec, codec.Info.WithColorType(SKColorType.Bgra8888).WithAlphaType(SKAlphaType.Unpremul));
            return whole is null ? null : Look(width, height, whole);
        }
        return Look(width, height, bitmap);
    }

    static ImageLook Look(int width, int height, SKBitmap bitmap)
    {
        // Bgra8888 in memory is 0xAARRGGBB as a little-endian int.
        var pixels = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, int>(bitmap.GetPixelSpan());
        return ImageLook.FromPixels(width, height, pixels[..(bitmap.Width * bitmap.Height)], bitmap.Width);
    }
}
