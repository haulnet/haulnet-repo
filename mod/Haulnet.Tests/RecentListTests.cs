using System.Linq;
using Xunit;

namespace Haulnet.Tests;

public class RecentListTests
{
    private static ServerAddress Address(string text)
    {
        Assert.True(ServerAddress.TryParse(text, out var address, out _));
        return address;
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("127.0.0.1:28000")]
    [InlineData("127.1.2.3")]
    [InlineData("localhost")]
    [InlineData("LOCALHOST:27000")]
    [InlineData("[::1]")]
    [InlineData("[::1]:27100")]
    public void AServerOnThisPcIsNotRemembered(string address)
    {
        Assert.Equal("", RecentList.Add("", Address(address), "Mine"));
        Assert.Equal("play.example.org|Other", RecentList.Add("play.example.org|Other", Address(address), "Mine"));
    }

    [Fact]
    public void EntriesOfThisPcFromOlderVersionsAreNotShown()
    {
        var list = RecentList.Parse("a.example.org:27000|A;127.0.0.1|Mine;localhost:27100;[::1];b.example.org|B");
        Assert.Equal(new[] { "a.example.org:27000", "b.example.org" }, list.Select(r => r.Address.ToString()));
    }

    [Fact]
    public void TheNextServerRemovesThemFromTheConfig() =>
        Assert.Equal("b.example.org|B;a.example.org|A",
            RecentList.Add("127.0.0.1|Mine;a.example.org|A", Address("b.example.org"), "B"));

    [Theory]
    [InlineData("192.168.10.127")] // This PC's LAN address and other PCs of the network stay.
    [InlineData("10.0.0.5:27100")]
    [InlineData("localhost.example.org")]
    [InlineData("[2001:db8::1]:27000")]
    public void OtherServersAreRemembered(string address) =>
        Assert.Equal(address, RecentList.Add("", Address(address), ""));

    [Fact]
    public void AServerPlayedOnAgainMovesToTheTopAndKeepsItsName() =>
        Assert.Equal("b.example.org:27000|B;a.example.org|A",
            RecentList.Add("a.example.org|A;b.example.org|B", Address("b.example.org:27000"), ""));

    [Fact]
    public void AtMostFiveAreKept() =>
        Assert.Equal("f;a;b;c;d", RecentList.Add("a;b;c;d;e", Address("f"), ""));
}
