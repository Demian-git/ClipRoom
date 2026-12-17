using System.Net;
using QRCoder;

namespace ClipRoom.Core;

/// <summary>
/// Everything needed to enter in one scan: the invite, its code, and where the host is, so that it
/// also works where devices cannot find each other.
/// </summary>
public sealed record Ticket(Guid Invite, string Code, IPAddress? Host, int TcpPort, int UdpPort)
{
    const string Prefix = "CLIPROOM";

    public override string ToString() =>
        string.Join(':', Prefix, Invite.ToString("N").ToUpperInvariant(), Code, Host?.ToString() ?? "", TcpPort, UdpPort);

    public static Ticket? Parse(string? text) =>
        text?.Trim().Split(':') is [Prefix, var invite, var code, var host, var tcp, var udp]
        && Guid.TryParseExact(invite, "N", out var id) && InviteCode.IsComplete(code)
        && ushort.TryParse(tcp, out var tcpPort) && ushort.TryParse(udp, out var udpPort) && tcpPort > 0 && udpPort > 0
            ? new Ticket(id, InviteCode.Normalize(code), IPAddress.TryParse(host, out var ip) ? ip : null, tcpPort, udpPort) : null;

    /// <summary>The QR picture, true is dark. It needs a light margin of four cells around it.</summary>
    public bool[,] Qr()
    {
        using var data = QRCodeGenerator.GenerateQrCode(ToString(), QRCodeGenerator.ECCLevel.M);
        var rows = data.ModuleMatrix;
        // The generator adds that margin already.
        var side = rows.Count - 8;
        var cells = new bool[side, side];
        for (var y = 0; y < side; y++)
            for (var x = 0; x < side; x++) cells[x, y] = rows[y + 4][x + 4];
        return cells;
    }
}
