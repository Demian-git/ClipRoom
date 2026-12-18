// A member without a screen, to try the apps against. Usage: ClipRoom.Cli <state file> <device name>
// Then one command per line: create <name> | invite [standing] | join <code> | scan <ticket> | address <ip> | text <words> | image <png file> | status | allow | refuse | remove <name> | leave | quit
using ClipRoom.Core;

using var session = new ClipSession(Path.GetFullPath(args[0]), "desktop", args[1], o => o with { Sweep = args.Contains("--sweep") });
void Say(string line) { Console.WriteLine(line); Console.Out.Flush(); }
session.Apply += c =>
{
    Say($"GOT {c.Content.Kind} from {c.OriginName}: {c.Content.Preview()}");
    if (c.Content.Kind == ClipKind.Image) File.WriteAllBytes(args[0] + ".png", c.Content.Data);
};
session.Node.GuestArrived += g => Say($"GUEST {g.Name}/{g.Platform}");
session.Evicted += () => Say($"EVICTED from {session.EvictedFrom}");
while (Console.ReadLine() is { } line)
{
    var (command, rest) = line.Split(' ', 2) is [var c, var r] ? (c, r) : (line, "");
    switch (command)
    {
        case "create": await session.CreateAsync(rest); Say($"ROOM {rest} {session.Node.Ticket}"); break;
        case "invite": await session.InviteAsync(rest == "standing"); Say($"INVITE {session.Node.Ticket}"); break;
        case "scan": Say($"JOIN {await session.JoinAsync(Ticket.Parse(rest)!)}"); break;
        case "join":
            var nearby = session.Node.NearbyRooms;
            Say(nearby.Count == 0 ? "NO ROOM" : $"JOIN {await session.JoinAsync(nearby[0], rest)}");
            break;
        case "address": Say($"ADDRESS {session.SetAddress(rest)}"); break;
        case "text": Say($"SENT {session.Copied(ClipContent.FromText(rest))}"); break;
        case "image": Say($"SENT {session.Copied(ClipContent.FromImage(File.ReadAllBytes(rest)))}"); break;
        case "status":
            Say($"IN {session.Node.Room?.Name ?? "-"}; DEVICES {string.Join(", ", session.Node.Devices.Select(m => $"{m.Name}/{m.Platform}/{(m.Connected ? "on" : "off")}"))}; NEARBY {string.Join(", ", session.Node.NearbyRooms.Select(n => $"{n.Name}"))}");
            break;
        case "allow" or "refuse": foreach (var g in session.Node.Guests) session.Answer(g.Id, command == "allow"); break;
        case "remove": foreach (var d in session.Node.Devices.Where(d => d.Name == rest)) session.Remove(d.Id); break;
        case "leave": session.Leave(); break;
        case "quit": return;
    }
}
