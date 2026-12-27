using System;
using System.Collections.Generic;
using System.Linq;

namespace Haulnet;

/// <summary>
/// The recent servers as the config stores them: <c>host[:port]|name</c>, separated by ';', newest first.
/// A server on this PC (a loopback address) is never one of them: while it runs it has its own row, "This PC", and
/// when it does not, the entry would only be a dead row above the cities (haulnet-repo #70).
/// </summary>
internal static class RecentList
{
    private const int MaxEntries = 5;

    /// <summary>Entries that cannot be shown are left out, among them loopback ones written by mod 0.5.0 and older.</summary>
    public static List<KnownServer> Parse(string text)
    {
        var result = new List<KnownServer>();
        foreach (var entry in KnownServer.Split(text))
        {
            var split = entry.IndexOf('|');
            var address = split >= 0 ? entry.Substring(0, split) : entry;
            var name = split >= 0 ? entry.Substring(split + 1) : "";
            if (ServerAddress.TryParse(address, out var parsed, out _) && !parsed.IsLoopback)
            {
                result.Add(new KnownServer(parsed, ServerName.Clean(name), saved: false));
            }
        }

        return result;
    }

    /// <summary>The list with <paramref name="address"/> at the top; an empty name keeps the one known before.</summary>
    public static string Add(string text, ServerAddress address, string name)
    {
        if (address.IsLoopback)
        {
            return text;
        }

        var list = Parse(text);
        var previous = list.FirstOrDefault(r => r.Address.SameAs(address));
        if (name.Length == 0 && previous != null)
        {
            name = previous.Name;
        }

        list.RemoveAll(r => r.Address.SameAs(address));
        list.Insert(0, new KnownServer(address, ServerName.Clean(name), saved: false));
        return string.Join(";", list.Take(MaxEntries).Select(r =>
            r.Name.Length > 0 ? $"{r.Address}|{r.Name}" : r.Address.ToString()));
    }
}
