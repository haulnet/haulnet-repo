using System.Net;
using Xunit;

namespace Haulnet.Tests;

/// <summary>Which ICMP answers are checked for a VPN client answering them, and which value the row then shows.</summary>
public class IcmpSourceTests
{
    [Theory]
    [InlineData("109.172.100.169", 1, true)] // moscow-1 behind Happ TUN, 2026-12-19
    [InlineData("45.135.232.206", 5, true)]
    [InlineData("2a01:4f8::1", 0, true)]
    [InlineData("109.172.100.169", 6, false)] // Slow enough to be real.
    [InlineData("109.172.100.169", -1, false)] // No answer: nothing to doubt.
    [InlineData("127.0.0.1", 0, false)]
    [InlineData("::1", 0, false)]
    [InlineData("192.168.10.127", 1, false)]
    [InlineData("10.0.0.5", 1, false)]
    [InlineData("172.16.0.1", 1, false)]
    [InlineData("172.31.255.1", 1, false)]
    [InlineData("172.32.0.1", 1, true)]
    [InlineData("100.64.0.1", 1, false)] // CGNAT, also Tailscale.
    [InlineData("100.128.0.1", 1, true)]
    [InlineData("169.254.1.1", 1, false)]
    [InlineData("26.198.203.236", 1, true)] // Radmin VPN uses public 26/8: checked, its peers are not answered by TUN clients.
    [InlineData("fe80::1", 1, false)]
    [InlineData("fd00::1", 1, false)]
    [InlineData("::ffff:192.168.1.2", 1, false)]
    public void ChecksOnlyFastPublicAnswers(string ip, int icmpMs, bool check) =>
        Assert.Equal(check, ServerStatus.ShouldCheckIcmpSource(IPAddress.Parse(ip), icmpMs));

    [Fact]
    public void LocalIcmpAnswerFallsBackToTheStatusAnswer()
    {
        var status = new ServerStatus { IcmpMs = 1, AnswerMs = 98, IcmpAnsweredLocally = true };
        Assert.Equal(98, status.PingMs);
        Assert.True(status.PingFromAnswer);
    }

    [Fact]
    public void LocalIcmpAnswerWithoutStatusShowsNoPing()
    {
        var status = new ServerStatus { IcmpMs = 1, IcmpAnsweredLocally = true };
        Assert.Equal(-1, status.PingMs);
        Assert.False(status.PingFromAnswer);
    }

    [Fact]
    public void ServerIcmpAnswerStaysFirst()
    {
        var status = new ServerStatus { IcmpMs = 48, AnswerMs = 50 };
        Assert.Equal(48, status.PingMs);
        Assert.False(status.PingFromAnswer);
    }
}
