using System.Net;
using PcMaintenance.Remote.Core.Discovery;

namespace PcMaintenance.Remote.Core.Tests;

public class LanDiscoveryTests
{
    private static LanAgentInfo Sample(string code = "123456789") =>
        new() { Code = code, Name = "會議室電腦", Port = 18010, Version = "0.2.0" };

    [Fact]
    public void Query_round_trips_with_and_without_code()
    {
        Assert.True(LanDiscoveryProtocol.TryDecodeQuery(LanDiscoveryProtocol.EncodeQuery("123 456 789"), out var code));
        Assert.Equal("123456789", code);
        Assert.True(LanDiscoveryProtocol.TryDecodeQuery(LanDiscoveryProtocol.EncodeQuery(null), out var none));
        Assert.Null(none);
    }

    [Fact]
    public void Reply_round_trips()
    {
        Assert.True(LanDiscoveryProtocol.TryDecodeReply(LanDiscoveryProtocol.EncodeReply(Sample()), out var info));
        Assert.Equal(Sample(), info);
    }

    [Fact]
    public void Packets_with_wrong_magic_or_bad_fields_are_ignored()
    {
        Assert.False(LanDiscoveryProtocol.TryDecodeQuery("hello"u8.ToArray(), out _));
        Assert.False(LanDiscoveryProtocol.TryDecodeReply(LanDiscoveryProtocol.EncodeQuery(null), out _)); // 查詢不是回覆
        Assert.False(LanDiscoveryProtocol.TryDecodeReply(LanDiscoveryProtocol.EncodeReply(Sample("12345")), out _)); // 代碼不是 9 碼
        Assert.False(LanDiscoveryProtocol.TryDecodeReply(LanDiscoveryProtocol.EncodeReply(Sample() with { Port = 0 }), out _));
        Assert.False(LanDiscoveryProtocol.TryDecodeReply(new byte[2000], out _)); // 太大
    }

    [Theory]
    [InlineData("123 456 789", "123456789")]
    [InlineData("123-456-789", "123456789")]
    [InlineData(" 12 3abc", "123")]
    [InlineData(null, "")]
    public void NormalizeCode_keeps_only_digits(string? input, string expected) =>
        Assert.Equal(expected, LanDiscoveryProtocol.NormalizeCode(input));

    [Fact]
    public void FormatCode_groups_digits_in_threes() =>
        Assert.Equal("123 456 789", LanDiscoveryProtocol.FormatCode("123456789"));

    [Fact]
    public async Task Finder_finds_responder_by_code_and_lists_it()
    {
        using var responder = new LanResponder(() => Sample(), IPAddress.Loopback, port: 0);
        responder.Start();
        using var cts = new CancellationTokenSource();
        var running = responder.RunAsync(cts.Token);
        try
        {
            var byCode = await LanFinder.FindAsync("123 456 789", TimeSpan.FromSeconds(2), responder.BoundPort);
            var agent = Assert.Single(byCode);
            Assert.Equal("123456789", agent.Code);
            Assert.Equal("會議室電腦", agent.Name);
            Assert.Equal(IPAddress.Loopback, agent.Address);
            Assert.Equal(18010, agent.Port);

            var all = await LanFinder.FindAsync(null, TimeSpan.FromSeconds(1), responder.BoundPort);
            Assert.Single(all);

            var other = await LanFinder.FindAsync("999999999", TimeSpan.FromMilliseconds(800), responder.BoundPort);
            Assert.Empty(other);
        }
        finally
        {
            cts.Cancel();
            await running;
        }
    }

    [Fact]
    public async Task A_remembered_address_outside_the_broadcast_range_is_queried_directly()
    {
        using var responder = new LanResponder(() => Sample(), IPAddress.Loopback, port: 0);
        responder.Start();
        using var cts = new CancellationTokenSource();
        var running = responder.RunAsync(cts.Token);
        // 廣播送到另一個沒人聽的 port，只有直接查詢上次的位址才會到被控端（模擬不同網段）。
        using var silent = new System.Net.Sockets.UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        int unusedPort = ((IPEndPoint)silent.Client.LocalEndPoint!).Port;
        var remembered = new[] { new IPEndPoint(IPAddress.Loopback, responder.BoundPort) };
        try
        {
            Assert.Empty(await LanFinder.FindAsync("123456789", TimeSpan.FromMilliseconds(800), unusedPort));
            var found = Assert.Single(await LanFinder.FindAsync("123456789", TimeSpan.FromSeconds(2), unusedPort, remembered));
            Assert.Equal(IPAddress.Loopback, found.Address);
            Assert.Empty(await LanFinder.FindAsync("999999999", TimeSpan.FromMilliseconds(800), unusedPort, remembered));
        }
        finally
        {
            cts.Cancel();
            await running;
        }
    }

    [Fact]
    public async Task Finder_rejects_malformed_code()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => LanFinder.FindAsync("12345", TimeSpan.FromMilliseconds(100)));
    }
}
