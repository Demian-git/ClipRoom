using Android.Content;
using Android.Graphics;
using ClipRoom.Core;
using Uri = Android.Net.Uri;

namespace ClipRoom.Droid;

static class Pictures
{
    /// <summary>Longest side of a photo that is sent: sharp on any screen, about 1 MB.</summary>
    const int PhotoSide = 2560;

    public static bool IsImage(Context context, Uri uri, ClipDescription? about = null) =>
        (context.ContentResolver!.GetType(uri) ?? "").StartsWith("image/") || about?.HasMimeType("image/*") == true;

    /// <summary>PNG and JPEG are passed on untouched, anything else (WebP, HEIC, GIF) as PNG or JPEG.</summary>
    public static ClipContent? Read(Context context, Uri uri)
    {
        try
        {
            using (var stream = context.ContentResolver!.OpenInputStream(uri))
            {
                if (stream is null) return null;
                var head = new byte[8];
                var got = stream.ReadAtLeast(head, 8, throwOnEndOfStream: false);
                ReadOnlySpan<byte> png = [0x89, 0x50, 0x4E, 0x47], jpeg = [0xFF, 0xD8, 0xFF];
                if (got == 8 && (head.AsSpan().StartsWith(png) || head.AsSpan().StartsWith(jpeg)))
                {
                    var all = new MemoryStream();
                    all.Write(head);
                    var buffer = new byte[81920];
                    while (all.Length <= ClipContent.MaxBytes && stream.Read(buffer) is var n and > 0) all.Write(buffer, 0, n);
                    if (all.Length <= ClipContent.MaxBytes) return ClipContent.FromImage(all.ToArray());
                }
            }
            return Encode(ImageDecoder.CreateSource(context.ContentResolver!, uri), photo: false);
        }
        catch (Exception e) when (e is Java.Lang.Exception or IOException) { return null; }
    }

    public static ClipContent? ReadPhoto(Java.IO.File file)
    {
        try { return Encode(ImageDecoder.CreateSource(file), photo: true); }
        catch (Exception e) when (e is Java.Lang.Exception or IOException) { return null; }
    }

    static ClipContent? Encode(ImageDecoder.Source source, bool photo)
    {
        // The decoder also turns photos the right way up.
        using var bitmap = ImageDecoder.DecodeBitmap(source, new Fit(PhotoSide));
        if (bitmap is null) return null;
        var output = new MemoryStream();
        if (photo || !bitmap.HasAlpha) bitmap.Compress(Bitmap.CompressFormat.Jpeg!, 90, output);
        else bitmap.Compress(Bitmap.CompressFormat.Png!, 100, output);
        return output.Length is > 0 and <= ClipContent.MaxBytes ? ClipContent.FromImage(output.ToArray()) : null;
    }

    /// <summary>A small square for lists.</summary>
    public static Bitmap? Thumbnail(byte[] data, int side)
    {
        try { return ImageDecoder.DecodeBitmap(ImageDecoder.CreateSource(Java.Nio.ByteBuffer.Wrap(data)!), new Fit(side * 2)); }
        catch (Java.Lang.Exception) { return null; }
    }

    sealed class Fit(int side) : Java.Lang.Object, ImageDecoder.IOnHeaderDecodedListener
    {
        public void OnHeaderDecoded(ImageDecoder decoder, ImageDecoder.ImageInfo info, ImageDecoder.Source source)
        {
            decoder.Allocator = ImageDecoderAllocator.Software;
            var longest = Math.Max(info.Size.Width, info.Size.Height);
            if (longest <= side) return;
            decoder.SetTargetSize(Math.Max(1, info.Size.Width * side / longest), Math.Max(1, info.Size.Height * side / longest));
        }
    }
}
