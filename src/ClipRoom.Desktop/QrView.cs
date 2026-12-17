using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace ClipRoom.Desktop;

/// <summary>A QR code. Cameras want dark cells on light, so this is the one light surface.</summary>
public sealed class QrView : Control
{
    static readonly IBrush Light = new SolidColorBrush(Color.Parse("#F2F4F7")), Dark = new SolidColorBrush(Color.Parse("#0B0C0E"));
    bool[,]? cells;

    public bool[,]? Cells { get => cells; set { cells = value; InvalidateVisual(); } }

    public override void Render(DrawingContext context)
    {
        context.DrawRectangle(Light, null, new RoundedRect(new Rect(Bounds.Size), 8));
        if (cells is null) return;
        var n = cells.GetLength(0);
        // Whole pixels per cell keep the edges sharp.
        var scale = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;
        var cell = Math.Floor(Bounds.Width * scale / (n + 6)) / scale;
        var start = Math.Round((Bounds.Width - cell * n) / 2 * scale) / scale;
        for (var y = 0; y < n; y++)
            for (var x = 0; x < n; x++)
                if (cells[x, y]) context.FillRectangle(Dark, new Rect(start + x * cell, start + y * cell, cell, cell));
    }
}
