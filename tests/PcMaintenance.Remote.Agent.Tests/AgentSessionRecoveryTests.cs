using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using PcMaintenance.Remote.Agent.Capture;
using PcMaintenance.Remote.Agent.Session;
using PcMaintenance.Remote.Core.Protocol;
using PcMaintenance.Remote.Core.Transport;

namespace PcMaintenance.Remote.Agent.Tests;

/// <summary>
/// 擷取暫時失敗（對方出現 UAC 權限確認、鎖定畫面時就是這樣）時，連線不能斷、擷取不能停：
/// 要持續回報「畫面暫時看不到」，恢復後自動接上畫面。要真的桌面與顯示卡，只在本機跑（CI 不跑）。
/// </summary>
public class AgentSessionRecoveryTests
{
    [Fact]
    public async Task Capture_failures_are_reported_and_the_picture_comes_back_without_reconnecting()
    {
        var clock = Stopwatch.StartNew();
        long blockedUntilMs = 2500;
        int factoryCalls = 0;
        DesktopDuplicator Create(int index)
        {
            Interlocked.Increment(ref factoryCalls);
            if (clock.ElapsedMilliseconds < Interlocked.Read(ref blockedUntilMs)) throw new InvalidOperationException("模擬安全桌面：擷取被拒");
            return new DesktopDuplicator(index);
        }

        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(12));

        var agent = Task.Run(async () =>
        {
            using var conn = await listener.AcceptTcpClientAsync(cts.Token);
            var link = await SecureSession.HandshakeAsync(conn.GetStream(), isInitiator: false, cts.Token);
            await using var session = new AgentSession(link, new AgentSessionOptions { CreateCapturer = Create });
            try { await session.RunAsync(cts.Token); } catch (OperationCanceledException) { }
        });

        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, port);
        using var link = await SecureSession.HandshakeAsync(tcp.GetStream(), isInitiator: true, cts.Token);

        var events = new List<(TimeSpan At, string What)>();
        bool switched = false;
        try
        {
            while (clock.Elapsed < TimeSpan.FromSeconds(10))
            {
                var msg = await link.ReceiveAsync(cts.Token);
                if (msg is null) break;
                var (type, payload) = msg.Value;
                if (type == FrameType.Video) events.Add((clock.Elapsed, "video"));
                else if (type == FrameType.StreamStats && StreamFeedback.TryDecodeStats(payload, out var s))
                    events.Add((clock.Elapsed, s.ScreenBlocked ? "blocked" : "stats"));

                // 畫面恢復後切換螢幕，而且切換時又擷取不到 2 秒：模擬連線中途碰到 UAC
                if (!switched && type == FrameType.Video && clock.Elapsed > TimeSpan.FromSeconds(4))
                {
                    switched = true;
                    Interlocked.Exchange(ref blockedUntilMs, clock.ElapsedMilliseconds + 2000);
                    await link.SendAsync(FrameType.MonitorSwitch, MonitorProtocol.EncodeSwitch(0), cts.Token);
                }
            }
        }
        catch (OperationCanceledException) { }
        cts.Cancel();
        await agent;
        listener.Stop();

        Assert.True(switched, "第一次恢復後應該收到畫面");
        var firstVideo = events.First(e => e.What == "video").At;
        Assert.Contains(events, e => e.What == "blocked" && e.At < firstVideo);   // 恢復前有告訴控制端
        Assert.True(firstVideo >= TimeSpan.FromSeconds(2.4), $"擷取被拒期間不該有畫面（第一張在 {firstVideo}）");

        var switchAt = events.First(e => e.What == "video" && e.At > TimeSpan.FromSeconds(4)).At;
        var blockedAgain = events.Where(e => e.What == "blocked" && e.At > switchAt).ToList();
        Assert.NotEmpty(blockedAgain);                                                // 中途又擷取不到也有回報
        Assert.Contains(events, e => e.What == "video" && e.At > blockedAgain[^1].At); // 之後畫面又回來
        Assert.True(factoryCalls >= 4, $"應該有重試（呼叫 {factoryCalls} 次）");
    }
}
