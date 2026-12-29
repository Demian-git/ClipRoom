using System.Collections.Concurrent;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using ClipRoom.Core;
using SkiaSharp;

namespace ClipRoom.Desktop;

/// <summary>
/// The Windows clipboard through Win32, on its own thread with a hidden window. Windows tells that
/// window about every copy, so there is no polling.
/// </summary>
[SupportedOSPlatform("windows")]
sealed partial class WinClipboard : IDisposable
{
    const uint CF_DIB = 8, CF_UNICODETEXT = 13, CF_HDROP = 15, CF_DIBV5 = 17;
    const uint WM_CLIPBOARDUPDATE = 0x031D, WM_APP = 0x8000, WM_QUIT = 0x0012;

    readonly Action<ClipContent> copied;
    readonly ConcurrentQueue<Action> work = new();
    readonly TaskCompletionSource ready = new();
    readonly uint png = RegisterClipboardFormatW("PNG");
    readonly uint excluded = RegisterClipboardFormatW("ExcludeClipboardContentFromMonitorProcessing");
    readonly uint ignored = RegisterClipboardFormatW("Clipboard Viewer Ignore");
    readonly uint inHistory = RegisterClipboardFormatW("CanIncludeInClipboardHistory");
    nint window;
    uint thread, own;

    public WinClipboard(Action<ClipContent> copied)
    {
        this.copied = copied;
        new Thread(Run) { IsBackground = true, Name = "clipboard" }.Start();
        ready.Task.GetAwaiter().GetResult();
    }

    void Run()
    {
        thread = GetCurrentThreadId();
        // HWND_MESSAGE: a window that only gets messages.
        window = CreateWindowExW(0, "STATIC", "ClipRoom clipboard", 0, 0, 0, 0, 0, -3, 0, 0, 0);
        if (window == 0 || !AddClipboardFormatListener(window))
        {
            ready.SetException(new Win32Exception(Marshal.GetLastPInvokeError()));
            return;
        }
        ready.SetResult();
        while (GetMessageW(out var m, 0, 0, 0) > 0)
        {
            try
            {
                if (m.message == WM_CLIPBOARDUPDATE) OnUpdate();
                else if (m.message == WM_APP) while (work.TryDequeue(out var action)) action();
                else DispatchMessageW(m);
            }
            catch (Exception e) { System.Diagnostics.Debug.WriteLine(e); /* one odd clip must not end sharing */ }
        }
        RemoveClipboardFormatListener(window);
        DestroyWindow(window);
    }

    /// <summary>Puts a clip on the clipboard. <paramref name="still"/> is asked right before.</summary>
    public void Set(ClipContent content, Func<bool> still)
    {
        work.Enqueue(() => { if (still()) Write(content); });
        PostThreadMessageW(thread, WM_APP, 0, 0);
    }

    /// <summary>The files and folders copied in Explorer, or none.</summary>
    public Task<List<string>> Files()
    {
        var done = new TaskCompletionSource<List<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        work.Enqueue(() =>
        {
            try { done.SetResult(ReadFiles()); }
            catch (Exception e) { done.SetException(e); }
        });
        PostThreadMessageW(thread, WM_APP, 0, 0);
        return done.Task;
    }

    List<string> ReadFiles()
    {
        if (!Open()) return [];
        try { return IsClipboardFormatAvailable(CF_HDROP) && GetClipboardData(CF_HDROP) is var drop && drop != 0 ? FilesIn(drop) : []; }
        finally { CloseClipboard(); }
    }

    /// <summary>The paths in a file list of Explorer, copied or dropped.</summary>
    internal static unsafe List<string> FilesIn(nint drop)
    {
        List<string> paths = [];
        var count = DragQueryFileW(drop, uint.MaxValue, null, 0);
        for (uint i = 0; i < count; i++)
        {
            var length = DragQueryFileW(drop, i, null, 0);
            if (length == 0) continue;
            var name = new char[length + 1];
            fixed (char* at = name)
                if (DragQueryFileW(drop, i, at, length + 1) == length) paths.Add(new string(name, 0, (int)length));
        }
        return paths;
    }

    void OnUpdate()
    {
        if (GetClipboardSequenceNumber() == own) return;
        if (Read() is { } content) copied(content);
    }

    bool Open()
    {
        // Another program may hold it for a moment.
        for (var i = 0; i < 20; i++)
        {
            if (OpenClipboard(window)) return true;
            Thread.Sleep(25);
        }
        return false;
    }

    ClipContent? Read()
    {
        byte[]? image = null;
        var isPng = false;
        if (!Open()) return null;
        try
        {
            // Password managers mark what nobody should keep or pass on.
            if (IsClipboardFormatAvailable(excluded) || IsClipboardFormatAvailable(ignored)) return null;
            if (IsClipboardFormatAvailable(inHistory) && Bytes(inHistory) is { Length: >= 4 } allowed && BitConverter.ToInt32(allowed) == 0) return null;

            // Office copies text with a picture of it: the text is what people mean.
            if (IsClipboardFormatAvailable(CF_UNICODETEXT) && Bytes(CF_UNICODETEXT) is { } raw)
            {
                var text = new string(MemoryMarshal.Cast<byte, char>(raw));
                var end = text.IndexOf('\0');
                if (end >= 0) text = text[..end];
                return text.Length == 0 ? null : ClipContent.FromText(text);
            }
            if (IsClipboardFormatAvailable(png)) { image = Bytes(png); isPng = image is not null; }
            image ??= IsClipboardFormatAvailable(CF_DIB) ? Bytes(CF_DIB) : null;
        }
        finally { CloseClipboard(); }
        // Encoding takes a while, so the clipboard is already free again here.
        if (image is null) return null;
        if (!isPng) image = DibToPng(image);
        return image is null ? null : ClipContent.FromImage(image);
    }

    static unsafe byte[]? Bytes(uint format)
    {
        var handle = GetClipboardData(format);
        if (handle == 0) return null;
        var size = GlobalSize(handle);
        if (size is 0 or > 512 * 1024 * 1024) return null;
        var at = GlobalLock(handle);
        if (at == 0) return null;
        try { return new ReadOnlySpan<byte>((void*)at, (int)size).ToArray(); }
        finally { GlobalUnlock(handle); }
    }

    void Write(ClipContent content)
    {
        List<(uint Format, byte[] Data)> items = [];
        if (content.Kind == ClipKind.Text)
        {
            var text = content.Text.ReplaceLineEndings("\r\n") + "\0";
            items.Add((CF_UNICODETEXT, MemoryMarshal.AsBytes(text.AsSpan()).ToArray()));
        }
        else
        {
            if (Decode(content.Data) is not { } picture) return;
            items.Add((png, picture.Png));
            items.Add((CF_DIB, picture.Dib));
        }
        if (!Open()) return;
        try
        {
            EmptyClipboard();
            foreach (var (format, data) in items) Put(format, data);
        }
        finally { CloseClipboard(); }
        own = GetClipboardSequenceNumber();
    }

    static unsafe void Put(uint format, byte[] data)
    {
        const uint GMEM_MOVEABLE = 2;
        var handle = GlobalAlloc(GMEM_MOVEABLE, (nuint)data.Length);
        if (handle == 0) return;
        data.CopyTo(new Span<byte>((void*)GlobalLock(handle), data.Length));
        GlobalUnlock(handle);
        // Windows owns the memory once this succeeds.
        if (SetClipboardData(format, handle) == 0) GlobalFree(handle);
    }

    // ---- Images: Windows programs speak DIB (a BMP without its file header) ----

    internal static byte[]? DibToPng(byte[] dib)
    {
        if (dib.Length < 40) return null;
        var headerSize = BitConverter.ToInt32(dib, 0);
        var bits = BitConverter.ToInt16(dib, 14);
        var compression = BitConverter.ToInt32(dib, 16);
        var used = BitConverter.ToInt32(dib, 32);
        var palette = bits <= 8 ? (used == 0 ? 1 << bits : used) * 4 : 0;
        var masks = headerSize == 40 && compression == 3 ? 12 : 0;
        var file = new byte[14 + dib.Length];
        file[0] = (byte)'B';
        file[1] = (byte)'M';
        BitConverter.TryWriteBytes(file.AsSpan(2), file.Length);
        BitConverter.TryWriteBytes(file.AsSpan(10), 14 + headerSize + masks + palette);
        dib.CopyTo(file, 14);
        using var bitmap = SKBitmap.Decode(file);
        if (bitmap is null) return null;
        using var data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        return data?.ToArray();
    }

    static (byte[] Png, byte[] Dib)? Decode(byte[] file)
    {
        using var codec = SKCodec.Create(new SKMemoryStream(file));
        // Read the size first: a small file can claim a picture that would fill the memory.
        if (codec is null || (long)codec.Info.Width * codec.Info.Height > 100_000_000) return null;
        using var source = SKBitmap.Decode(codec);
        if (source is null) return null;
        var (w, h) = (source.Width, source.Height);
        // A photo is already what is needed: only a picture that can be clear, or comes in other colours, is drawn anew.
        var ready = source.ColorType == SKColorType.Bgra8888 && source.AlphaType == SKAlphaType.Opaque;
        using var drawn = ready ? null : new SKBitmap(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul));
        var flat = drawn ?? source;
        if (drawn is not null)
        {
            using var canvas = new SKCanvas(drawn);
            // Programs that read DIB ignore transparency, and would show black. PNG keeps it for the others.
            canvas.Clear(SKColors.White);
            canvas.DrawBitmap(source, 0, 0);
        }
        var stride = w * 4;
        var dib = GC.AllocateUninitializedArray<byte>(40 + stride * h);
        dib.AsSpan(0, 40).Clear();
        BitConverter.TryWriteBytes(dib.AsSpan(0), 40);
        BitConverter.TryWriteBytes(dib.AsSpan(4), w);
        BitConverter.TryWriteBytes(dib.AsSpan(8), h);
        BitConverter.TryWriteBytes(dib.AsSpan(12), (short)1);
        BitConverter.TryWriteBytes(dib.AsSpan(14), (short)32);
        BitConverter.TryWriteBytes(dib.AsSpan(20), stride * h);
        var pixels = flat.GetPixelSpan();
        for (var y = 0; y < h; y++) // bottom row first
            pixels.Slice(y * flat.RowBytes, stride).CopyTo(dib.AsSpan(40 + (h - 1 - y) * stride));
        if (codec.EncodedFormat == SKEncodedImageFormat.Png) return (file, dib);
        using var pixmap = flat.PeekPixels();
        // Not compressed: that took longer than all the rest, and this never leaves the computer.
        using var encoded = pixmap.Encode(new SKPngEncoderOptions(SKPngEncoderFilterFlags.None, 0));
        return encoded is null ? null : (encoded.ToArray(), dib);
    }

    public void Dispose() => PostThreadMessageW(thread, WM_QUIT, 0, 0);

    [StructLayout(LayoutKind.Sequential)]
    struct MSG { public nint hwnd; public uint message; public nint wParam, lParam; public uint time; public int x, y; }

    [LibraryImport("user32", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint CreateWindowExW(uint exStyle, string className, string name, uint style, int x, int y, int w, int h, nint parent, nint menu, nint instance, nint param);
    [LibraryImport("user32")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool DestroyWindow(nint window);
    [LibraryImport("user32", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool AddClipboardFormatListener(nint window);
    [LibraryImport("user32")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool RemoveClipboardFormatListener(nint window);
    [LibraryImport("user32")] private static partial int GetMessageW(out MSG message, nint window, uint min, uint max);
    [LibraryImport("user32")] private static partial nint DispatchMessageW(in MSG message);
    [LibraryImport("user32")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool PostThreadMessageW(uint thread, uint message, nint w, nint l);
    [LibraryImport("user32", StringMarshalling = StringMarshalling.Utf16)] private static partial uint RegisterClipboardFormatW(string name);
    [LibraryImport("user32")] private static partial uint GetClipboardSequenceNumber();
    [LibraryImport("user32")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool OpenClipboard(nint window);
    [LibraryImport("user32")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool CloseClipboard();
    [LibraryImport("user32")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool EmptyClipboard();
    [LibraryImport("user32")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool IsClipboardFormatAvailable(uint format);
    [LibraryImport("user32")] private static partial nint GetClipboardData(uint format);
    [LibraryImport("user32")] private static partial nint SetClipboardData(uint format, nint handle);
    [LibraryImport("kernel32")] private static partial uint GetCurrentThreadId();
    [LibraryImport("shell32")] private static unsafe partial uint DragQueryFileW(nint drop, uint index, char* file, uint length);
    [LibraryImport("kernel32")] private static partial nint GlobalAlloc(uint flags, nuint size);
    [LibraryImport("kernel32")] private static partial nint GlobalFree(nint handle);
    [LibraryImport("kernel32")] private static partial nint GlobalLock(nint handle);
    [LibraryImport("kernel32")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool GlobalUnlock(nint handle);
    [LibraryImport("kernel32")] private static partial nuint GlobalSize(nint handle);
}
