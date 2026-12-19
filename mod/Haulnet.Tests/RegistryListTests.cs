using System;
using System.IO;
using System.Linq;
using Xunit;

namespace Haulnet.Tests;

/// <summary>
/// Server lists as the region page reads them: the official list grouped by city, and a community's own list that may
/// leave cities out (ADR 0035, haulnet-repo #45).
/// </summary>
public class RegistryListTests
{
    private static readonly string Folder = Path.Combine(AppContext.BaseDirectory, "Fixtures", "ServerLists");

    private static RegistryListResult Parse(string json)
    {
        var result = RegistryList.Parse(json, out var error);
        Assert.True(result != null, error);
        return result!;
    }

    [Fact]
    public void OfficialListKeepsOneRowPerCity()
    {
        // https://servers.haulnet.cc/v1/servers.json as published on 2026-12-19.
        var list = Parse(File.ReadAllText(Path.Combine(Folder, "official-2026-12-19.json")));

        Assert.Equal(new[] { "moscow", "novosibirsk", "vladivostok" }, list.Cities.Select(c => c.Id));
        Assert.Equal("Europe [Moscow]", list.Cities[0].DisplayName);
        var server = Assert.Single(list.Cities[0].Servers);
        Assert.Equal("europe-moscow-1", server.Id);
        Assert.Equal("Europe [Moscow] #1", server.DisplayName);
        Assert.Equal("moscow-1.play.haulnet.cc", server.Address.Host);
        Assert.Equal(27080, server.StatusPort);
        Assert.Contains("v1.6.1", list.CompatibleLuxon);
        Assert.StartsWith("https://", list.StatusUrl);
        Assert.Equal(0, list.Skipped);
    }

    [Fact]
    public void OneCityPerServerWorkaroundStillWorks()
    {
        // The list from haulnet-repo #45: one city whose id is the server's host.
        var list = Parse(File.ReadAllText(Path.Combine(Folder, "issue-45-one-city-per-server.json")));

        var row = Assert.Single(list.Cities);
        Assert.Equal("lan-test", row.Id);
        Assert.Equal("This is a very long server list name", row.DisplayName);
        Assert.Equal("This is another really long name, shown only in the Lobby Menu", Assert.Single(row.Servers).DisplayName);
    }

    [Fact]
    public void ServersWithoutCitiesAreRowsOfTheirOwn()
    {
        var list = Parse("""
            { "schema_version": 1, "servers": [
              { "id": "a", "display_name": "Semibot Lounge", "host": "play.example.org", "port": 27000, "status_port": 27081 },
              { "display_name": "Backup", "host": "203.0.113.7", "port": 27100 },
              { "host": "2001:db8::5" } ] }
            """);

        Assert.Equal(new[] { "server:a", "server:203.0.113.7:27100", "server:[2001:db8::5]" }, list.Cities.Select(c => c.Id));
        Assert.Equal(new[] { "Semibot Lounge", "Backup", "[2001:db8::5]" }, list.Cities.Select(c => c.DisplayName));
        Assert.All(list.Cities, c => Assert.Single(c.Servers));
        Assert.Equal(27081, list.Cities[0].Servers[0].StatusPort);
        Assert.Equal(27100, list.Cities[1].Servers[0].Address.EffectivePort);
        Assert.Equal(27000, list.Cities[2].Servers[0].Address.EffectivePort); // No port: the default.
        Assert.Equal(27080, list.Cities[2].Servers[0].StatusPort);
        Assert.Equal("", list.Cities[2].Servers[0].DisplayName); // The lobby line then uses the server's own name.
    }

    [Fact]
    public void CitiesComeFirstThenServersWithoutACity()
    {
        var list = Parse("""
            { "schema_version": 1,
              "cities": [ { "id": "berlin", "display_name": "Europe [Berlin]" }, { "id": "empty", "display_name": "No servers" },
                          { "id": "lima" } ],
              "servers": [
                { "id": "solo", "display_name": "Our server", "host": "solo.example.org" },
                { "id": "b1", "city": "berlin", "host": "b1.example.org", "port": 27000 },
                { "id": "x", "city": "atlantis", "host": "x.example.org", "port": 27000 },
                { "id": "b2", "city": "berlin", "host": "b2.example.org", "port": 27000 },
                { "id": "l1", "city": "lima", "host": "l1.example.org", "port": 27000 } ] }
            """);

        Assert.Equal(new[] { "berlin", "lima", "server:solo", "server:x" }, list.Cities.Select(c => c.Id));
        Assert.Equal(new[] { "b1", "b2" }, list.Cities[0].Servers.Select(s => s.Id));
        Assert.Equal("lima", list.Cities[1].DisplayName); // A city without a name shows its id.
    }

    [Fact]
    public void UnusableServersAreCountedNotShown()
    {
        var list = Parse("""
            { "schema_version": 1, "servers": [
              { "id": "ok", "host": "ok.example.org" },
              { "id": "no-host", "port": 27000 },
              { "id": "bad-port", "host": "bad.example.org", "port": 70000 },
              { "id": "bad-host", "host": "not a host" } ] }
            """);

        Assert.Equal("server:ok", Assert.Single(list.Cities).Id);
        Assert.Equal(3, list.Skipped);
    }

    [Theory]
    [InlineData("{ \"schema_version\": 2, \"servers\": [] }", "schema_version 2, expected 1")]
    [InlineData("{ \"servers\": [] }", "schema_version 0, expected 1")]
    public void OtherSchemaVersionsAreRejected(string json, string expected)
    {
        Assert.Null(RegistryList.Parse(json, out var error));
        Assert.Equal(expected, error);
    }

    [Fact]
    public void NotJsonIsRejected()
    {
        Assert.Null(RegistryList.Parse("<html>", out var error));
        Assert.StartsWith("not JSON", error);
    }

    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("127.0.0.2:27100", true)]
    [InlineData("[::1]", true)]
    [InlineData("localhost", true)]
    [InlineData("LocalHost:28000", true)]
    [InlineData("192.168.10.127", false)]
    [InlineData("26.198.203.236", false)]
    [InlineData("moscow-1.play.haulnet.cc", false)]
    public void LoopbackAddressesAreThisPc(string text, bool loopback)
    {
        Assert.True(ServerAddress.TryParse(text, out var address, out _));
        Assert.Equal(loopback, address.IsLoopback);
    }
}
