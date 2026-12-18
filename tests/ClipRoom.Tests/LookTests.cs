using ClipRoom.Core;
using ClipRoom.Desktop;
using SkiaSharp;
using Xunit;

namespace ClipRoom.Tests;

public class LookTests
{
    public LookTests() => ClipContent.LookAt = PictureLook.Of;

    /// <summary>A photo-like picture: a gradient with a few shapes on it.</summary>
    static SKBitmap Picture(int width, int height, bool mark = false, bool clear = false)
    {
        var bitmap = new SKBitmap(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var canvas = new SKCanvas(bitmap);
        if (clear) canvas.Clear(SKColors.Transparent);
        else
        {
            using var shade = new SKPaint { Shader = SKShader.CreateLinearGradient(new(0, 0), new(width, height), [SKColors.SkyBlue, SKColors.DarkSlateGray], SKShaderTileMode.Clamp) };
            canvas.DrawRect(0, 0, width, height, shade);
        }
        using var ink = new SKPaint { Color = SKColors.OrangeRed, IsAntialias = true };
        canvas.DrawCircle(width * 0.3f, height * 0.4f, width * 0.15f, ink);
        canvas.DrawRect(width * 0.6f, height * 0.6f, width * 0.25f, height * 0.2f, ink);
        if (mark)
        {
            using var pen = new SKPaint { Color = SKColors.White };
            canvas.DrawRect(width * 0.05f, height * 0.7f, width * 0.2f, height * 0.2f, pen);
        }
        return bitmap;
    }

    static ClipContent Save(SKBitmap bitmap, SKEncodedImageFormat format, int quality = 100, int? width = null)
    {
        using var scaled = width is { } w ? bitmap.Resize(new SKImageInfo(w, bitmap.Height * w / bitmap.Width), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear)) : bitmap.Copy();
        using var data = scaled.Encode(format, quality);
        return ClipContent.FromImage(data.ToArray());
    }

    [Fact]
    public void A_picture_saved_anew_is_the_same()
    {
        using var photo = Picture(1600, 1200);
        var original = Save(photo, SKEncodedImageFormat.Jpeg, 90);
        Assert.True(original.SameAs(Save(photo, SKEncodedImageFormat.Png)));
        Assert.True(original.SameAs(Save(photo, SKEncodedImageFormat.Jpeg, 60)));
        Assert.True(original.SameAs(Save(photo, SKEncodedImageFormat.Jpeg, 80, width: 640)));
        Assert.True(original.SameAs(Save(photo, SKEncodedImageFormat.Png, width: 200)));
    }

    [Fact]
    public void Another_picture_is_not()
    {
        using var photo = Picture(1600, 1200);
        using var marked = Picture(1600, 1200, mark: true);
        using var wide = Picture(1600, 900);
        var original = Save(photo, SKEncodedImageFormat.Png);
        Assert.False(original.SameAs(Save(marked, SKEncodedImageFormat.Png)));
        Assert.False(original.SameAs(Save(wide, SKEncodedImageFormat.Png)));
        Assert.False(original.SameAs(ClipContent.FromText("그림")));
    }

    [Fact]
    public void A_clear_picture_laid_on_white_is_the_same()
    {
        // Windows hands programs that know no transparency the picture on white.
        using var clear = Picture(400, 300, clear: true);
        using var white = new SKBitmap(400, 300, SKColorType.Bgra8888, SKAlphaType.Premul);
        using (var canvas = new SKCanvas(white)) { canvas.Clear(SKColors.White); canvas.DrawBitmap(clear, 0, 0); }
        Assert.True(Save(clear, SKEncodedImageFormat.Png).SameAs(Save(white, SKEncodedImageFormat.Png)));
    }

    [Fact]
    public void A_picture_saved_anew_is_not_sent_again()
    {
        using var photo = Picture(1200, 900);
        using var node = new ClipNode(new NodeOptions
        {
            DeviceId = Guid.NewGuid(), DeviceName = "pc", Platform = "test", UdpPort = 0, TcpPort = 0,
            Broadcast = false, Bind = System.Net.IPAddress.Loopback, BeaconEvery = TimeSpan.FromSeconds(5),
        });
        node.Start();
        node.Enter(Room.Create("r"));
        Assert.True(node.Publish(Save(photo, SKEncodedImageFormat.Jpeg, 90)));
        Assert.False(node.Publish(Save(photo, SKEncodedImageFormat.Png)));
        Assert.True(node.Publish(ClipContent.FromText("다음")));
        Assert.Single(node.History, c => c.Content.Kind == ClipKind.Image);
    }
}
