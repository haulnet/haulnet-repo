using System.Collections.Generic;
using System.Linq;

namespace Haulnet;

/// <summary>
/// Saved servers (config, edited by hand) and recent servers (filled automatically, like Valheim's "Recent").
/// There is no in-game editing: the game has no list-editing components, and old recent entries drop out.
/// </summary>
internal static class KnownServers
{
    /// <summary>Saved servers first, then recent ones that are not saved.</summary>
    public static List<KnownServer> All()
    {
        var saved = ParseSaved(Plugin.Settings.SavedServers);
        var recent = RecentList.Parse(Plugin.Settings.RecentServers)
            .Where(r => !saved.Any(s => s.Address.SameAs(r.Address)));
        return saved.Concat(recent).ToList();
    }

    /// <summary>Puts a server at the top of the recent list after a successful connection; not one on this PC.</summary>
    public static void AddRecent(ServerAddress address, string name) =>
        Plugin.Settings.RecentServers = RecentList.Add(Plugin.Settings.RecentServers, address, name);

    private static List<KnownServer> ParseSaved(string text)
    {
        var result = new List<KnownServer>();
        foreach (var entry in KnownServer.Split(text))
        {
            var split = entry.IndexOf('=');
            var name = split > 0 ? entry.Substring(0, split) : "";
            var address = split > 0 ? entry.Substring(split + 1) : entry;
            if (ServerAddress.TryParse(address, out var parsed, out _))
            {
                result.Add(new KnownServer(parsed, ServerName.Clean(name), saved: true));
            }
            else
            {
                Plugin.Log.LogWarning($"Config [Servers] Saved: ignoring '{entry}' (not a valid address).");
            }
        }

        return result;
    }
}
