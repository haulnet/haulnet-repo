using System;
using System.Collections.Generic;
using System.Linq;

namespace Haulnet;

/// <summary>A server listed on the region page: saved by hand in the config, or played on recently.</summary>
internal sealed class KnownServer
{
    public KnownServer(ServerAddress address, string name, bool saved)
    {
        Address = address;
        Name = name;
        Saved = saved;
    }

    public ServerAddress Address { get; }

    /// <summary>Name from the config or from the server's status endpoint; may be empty.</summary>
    public string Name { get; }

    public bool Saved { get; }

    public string Display => Name.Length > 0 ? $"{Name} · {Address.Display}" : Address.Display;

    /// <summary>Entries of a config list, separated by ';'.</summary>
    public static IEnumerable<string> Split(string text) =>
        text.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries).Select(e => e.Trim()).Where(e => e.Length > 0);
}
