using System;
using System.Collections.Generic;
using System.Linq;

namespace Haulnet;

/// <summary>A server from a server list (the official haulnet-servers list or a community's own).</summary>
internal sealed class RegistryServer
{
    public RegistryServer(string id, string displayName, string cityId, ServerAddress address, int statusPort)
    {
        Id = id;
        DisplayName = displayName;
        CityId = cityId;
        Address = address;
        StatusPort = statusPort;
    }

    public string Id { get; }
    public string DisplayName { get; }
    public string CityId { get; }
    public ServerAddress Address { get; }
    public int StatusPort { get; }
}

/// <summary>
/// One row on the region page: a city of the list with at least one server, or a server the list puts in no city.
/// </summary>
internal sealed class RegistryCity
{
    public RegistryCity(string id, string displayName, List<RegistryServer> servers)
    {
        Id = id;
        DisplayName = displayName;
        Servers = servers;
    }

    public string Id { get; }
    public string DisplayName { get; }
    public List<RegistryServer> Servers { get; }
}

/// <summary>The parsed list and what the reader needs besides its rows.</summary>
internal sealed class RegistryListResult
{
    public RegistryListResult(List<RegistryCity> cities, string[] compatibleLuxon, string statusUrl, int skipped)
    {
        Cities = cities;
        CompatibleLuxon = compatibleLuxon;
        StatusUrl = statusUrl;
        Skipped = skipped;
    }

    public List<RegistryCity> Cities { get; }
    public string[] CompatibleLuxon { get; }
    public string StatusUrl { get; }

    /// <summary>Servers left out because their host or port is unusable.</summary>
    public int Skipped { get; }
}

/// <summary>
/// Reads a server list, schema version 1 (format: the haulnet-servers repository). The official list groups every
/// server under a city; a community's own list may leave cities out, and a server without a listed city becomes a
/// row of its own (ADR 0035). Unknown fields are ignored. Kept free of game types so it can be tested without the game.
/// </summary>
internal static class RegistryList
{
    /// <summary>Prefix of the row id of a server without a city, so it cannot collide with a city id.</summary>
    public const string ServerRowPrefix = "server:";

    public static RegistryListResult? Parse(string text, out string error)
    {
        error = "";
        object? root;
        try
        {
            root = MiniJson.Parse(text);
        }
        catch (Exception e)
        {
            error = "not JSON: " + e.Message;
            return null;
        }

        var version = MiniJson.Int(root, "schema_version");
        if (version != 1)
        {
            error = $"schema_version {version}, expected 1";
            return null;
        }

        var compatible = MiniJson.Arr(MiniJson.Obj(root, "compatibility"), "luxon").OfType<string>().ToArray();
        var monitor = MiniJson.Str(root, "status_url");
        var statusUrl = Uri.TryCreate(monitor, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
            ? uri.AbsoluteUri
            : "";

        var cityIds = new HashSet<string>(MiniJson.Arr(root, "cities").Select(c => MiniJson.Str(c, "id")).Where(id => id.Length > 0));
        var grouped = new Dictionary<string, List<RegistryServer>>();
        var alone = new List<RegistryCity>();
        var skipped = 0;
        foreach (var server in MiniJson.Arr(root, "servers"))
        {
            if (!TryReadAddress(server, out var address))
            {
                skipped++;
                continue;
            }

            var cityId = MiniJson.Str(server, "city");
            var id = MiniJson.Str(server, "id");
            var name = ServerName.Clean(MiniJson.Str(server, "display_name"));
            var statusPort = MiniJson.Int(server, "status_port");
            var entry = new RegistryServer(id, name, cityId, address, statusPort is > 0 and <= 65535 ? statusPort : ServerAddress.DefaultStatusPort);
            if (cityIds.Contains(cityId))
            {
                if (!grouped.TryGetValue(cityId, out var list))
                {
                    grouped[cityId] = list = new List<RegistryServer>();
                }

                list.Add(entry);
            }
            else
            {
                var rowId = ServerRowPrefix + (id.Length > 0 ? id : address.ToString());
                alone.Add(new RegistryCity(rowId, name.Length > 0 ? name : address.Display, new List<RegistryServer> { entry }));
            }
        }

        var cities = new List<RegistryCity>();
        foreach (var city in MiniJson.Arr(root, "cities"))
        {
            var cityId = MiniJson.Str(city, "id");
            if (cityId.Length > 0 && grouped.TryGetValue(cityId, out var list))
            {
                grouped.Remove(cityId); // A city listed twice gets one row.
                var name = ServerName.Clean(MiniJson.Str(city, "display_name"));
                cities.Add(new RegistryCity(cityId, name.Length > 0 ? name : ServerName.Clean(cityId), list));
            }
        }

        cities.AddRange(alone);
        return new RegistryListResult(cities, compatible, statusUrl, skipped);
    }

    /// <summary><c>host</c> is required; <c>port</c> 0 or missing means the default port.</summary>
    private static bool TryReadAddress(object? server, out ServerAddress address)
    {
        address = default;
        var host = MiniJson.Str(server, "host").Trim();
        if (host.Length == 0 || host.StartsWith("[", StringComparison.Ordinal))
        {
            return false;
        }

        var port = MiniJson.Int(server, "port");
        var hostText = host.Contains(":") ? $"[{host}]" : host;
        return ServerAddress.TryParse(port != 0 ? $"{hostText}:{port}" : hostText, out address, out _);
    }
}
