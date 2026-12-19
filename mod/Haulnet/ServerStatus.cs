using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;

namespace Haulnet;

/// <summary>What a quick look at a server found. Every field is optional except <see cref="Resolved"/>.</summary>
internal sealed class ServerStatus
{
    public bool Resolved { get; set; }

    /// <summary>Best ICMP echo round trip in ms, or -1 when ICMP got no answer.</summary>
    public int IcmpMs { get; set; } = -1;

    /// <summary>
    /// Ms from sending <c>GET /status</c> to the first byte of the answer, or -1. Not the TCP connect time: a VPN
    /// client or transparent proxy on the path completes the handshake itself, which read a 120 ms server as 1 ms.
    /// Only the server can send the answer, so this is never shorter than the real round trip, at worst longer.
    /// </summary>
    public int AnswerMs { get; set; } = -1;

    /// <summary>
    /// ICMP was answered on this PC, not by the server: a VPN client in TUN mode (Happ, Xray, sing-box) answers every
    /// echo itself in about 1 ms, even for addresses nobody uses (<see cref="ShouldCheckIcmpSource"/>).
    /// <see cref="IcmpMs"/> is then ignored.
    /// </summary>
    public bool IcmpAnsweredLocally { get; set; }

    /// <summary>Round trip shown and ranked: ICMP from the server, else the status answer time, else -1.</summary>
    public int PingMs => IcmpTrusted ? IcmpMs : AnswerMs;

    /// <summary>The ping comes from the status answer because ICMP got no answer or was answered on this PC.</summary>
    public bool PingFromAnswer => !IcmpTrusted && AnswerMs >= 0;

    private bool IcmpTrusted => IcmpMs >= 0 && !IcmpAnsweredLocally;

    /// <summary>Faster than this from a public address is suspect; a VPN client's own answers take 0–2 ms.</summary>
    public const int SuspectIcmpMs = 5;

    /// <summary>
    /// True when an ICMP answer is fast enough to have come from this PC instead of the server: at most
    /// <see cref="SuspectIcmpMs"/> from an address outside this PC and the local network. Such a server is then
    /// checked against a documentation address (RFC 5737, RFC 3849) that nothing on the internet answers.
    /// Loopback, private, CGNAT and link-local servers answer that fast for real and are never checked.
    /// </summary>
    public static bool ShouldCheckIcmpSource(IPAddress ip, int icmpMs) =>
        icmpMs >= 0 && icmpMs <= SuspectIcmpMs && !IsLocalNetwork(ip);

    public static bool IsLocalNetwork(IPAddress ip)
    {
        if (IPAddress.IsLoopback(ip))
        {
            return true;
        }

        if (ip.IsIPv4MappedToIPv6)
        {
            ip = ip.MapToIPv4();
        }

        var b = ip.GetAddressBytes();
        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            return b[0] == 10
                   || (b[0] == 172 && (b[1] & 0xF0) == 16)
                   || (b[0] == 192 && b[1] == 168)
                   || (b[0] == 100 && (b[1] & 0xC0) == 64)
                   || (b[0] == 169 && b[1] == 254);
        }

        return ip.IsIPv6LinkLocal || (b[0] & 0xFE) == 0xFC;
    }

    /// <summary>
    /// The machine reported the game's UDP port unreachable: no server runs there, whatever the ping says. False
    /// also when the answer is unknown (a firewall dropped the probe).
    /// </summary>
    public bool GamePortClosed { get; set; }

    /// <summary>The haulnet-server status endpoint answered with 200.</summary>
    public bool HasStatus { get; set; }

    public string Name { get; set; } = "";
    public string Luxon { get; set; } = "";
    public bool Accepting { get; set; } = true;

    /// <summary>
    /// haulnet-server 0.1.0+: an update waits for the running games to end, so the server starts no new ones
    /// (it then also says accepting: false). Older servers do not send the field.
    /// </summary>
    public bool Draining { get; set; }

    public int Players { get; set; }
    public int Rooms { get; set; }

    /// <summary>Not accepting new games because it is about to update, not because it is full or closed.</summary>
    public bool Updating => HasStatus && !Accepting && Draining;

    /// <summary>
    /// Reads the body of <c>GET /status</c>. The object is flat and its fields are fixed (haulnet-server contract),
    /// so a full JSON parser is not needed. A missing field keeps its default; the name is returned as sent.
    /// </summary>
    public static ServerStatus Parse(string body) => new()
    {
        HasStatus = true,
        Name = JsonString(body, "name"),
        Luxon = JsonString(body, "luxon"),
        Accepting = !JsonFalse(body, "accepting"),
        Draining = JsonTrue(body, "draining"),
        Players = JsonInt(body, "players"),
        Rooms = JsonInt(body, "rooms"),
    };

    private static bool JsonFalse(string json, string key) => Regex.IsMatch(json, "\"" + key + "\"\\s*:\\s*false");

    private static bool JsonTrue(string json, string key) => Regex.IsMatch(json, "\"" + key + "\"\\s*:\\s*true");

    private static string JsonString(string json, string key)
    {
        var match = Regex.Match(json, "\"" + key + "\"\\s*:\\s*\"((?:[^\"\\\\]|\\\\.)*)\"");
        return match.Success ? Regex.Unescape(match.Groups[1].Value) : "";
    }

    private static int JsonInt(string json, string key)
    {
        var match = Regex.Match(json, "\"" + key + "\"\\s*:\\s*(\\d{1,9})");
        return match.Success ? int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture) : 0;
    }
}
