using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using PcMaintenance.Remote.Agent.Capture;
using PcMaintenance.Remote.Agent.SecureDesktop;
using PcMaintenance.Remote.Agent.Session;
using PcMaintenance.Remote.Core.Crypto;
using PcMaintenance.Remote.Core.Protocol;
using PcMaintenance.Remote.Core.Transport;
using PcMaintenance.Remote.Viewer.Net;

namespace PcMaintenance.Remote.Agent.Tests;

/// <summary>
/// 整條線：真的控制端（ViewerClient）↔ 真的被控端工作階段（AgentSession，擷取一直失敗＝對方停在安全桌面）↔ 測試用安全桌面程式。
/// 控制端要自動回覆題目、被控端轉送、授權後畫面改由安全桌面程式供應並編碼送到控制端解出來，鍵盤與 Ctrl+Alt+Del 送到安全桌面程式。
/// 要用 Media Foundation 編碼與解碼，只在本機跑（CI 不跑）。
/// </summary>
public class SecureDesktopFlowTests
{
    [Fact]
    public async Task A_paired_controller_sees_and_operates_the_secure_desktop_through_the_helper()
    {
        using var id = ControllerIdentity.Create();
        await using var helper = new FakeSecureDesktopHelper(
            new SecureDesktopGrant(new AllowPaired(id.Fingerprint), address => address == "127.0.0.1"));
        Vortice.MediaFoundation.MediaFactory.MFStartup(false).CheckError();

        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        var agent = Task.Run(async () =>
        {
            using var conn = await listener.AcceptTcpClientAsync(cts.Token);
            var link = await SecureSession.HandshakeAsync(conn.GetStream(), isInitiator: false, cts.Token);
            await DirectAuth.ServeAsync(link, (_, _, _) => Task.FromResult(DirectAuthDecision.Accepted(null)), cts.Token);
            var options = new AgentSessionOptions
            {
                CreateCapturer = _ => throw new InvalidOperationException("模擬安全桌面：一般權限擷取被拒"),
                SecureDesktop = true,
                CreateSecureDesktop = () => new SecureDesktopClient(helper.PipeName, trustOwner: _ => true),
                Info = new AgentInfo("123456789", "示範電腦", ["001122AABBCC"]),
            };
            await using var session = new AgentSession(link, options);
            try { await session.RunAsync(cts.Token); } catch (OperationCanceledException) { }
        });

        using var client = new ViewerClient { SecureDesktopIdentity = id };
        var states = new ConcurrentQueue<SecureDesktopState>();
        var gotFrame = new TaskCompletionSource<(int W, int H)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var gotInfo = new TaskCompletionSource<AgentInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.SecureDesktopStateChanged += states.Enqueue;
        client.FrameRendered += f => { gotFrame.TrySetResult((f.Width, f.Height)); f.Recycle(); };
        client.AgentInfoReceived += info => gotInfo.TrySetResult(info);
        var run = Task.Run(() => client.RunAsync("127.0.0.1", port, cts.Token, new DirectAuthRequest { AdminName = "測試" }));

        Assert.Equal(LeaseState.Granted, await helper.ProofResult.Task.WaitAsync(cts.Token)); // 控制端自動回覆、真的驗證通過
        var (w, h) = await gotFrame.Task.WaitAsync(cts.Token);                                  // 安全桌面的畫面送到控制端解出來
        Assert.Equal((640, 480), (w, h));
        Assert.Equal("123456789", (await gotInfo.Task.WaitAsync(cts.Token)).Code);

        await client.SendInputAsync(InputEvent.KeyDown(0x1C));
        await client.SendCtrlAltDelAsync();
        var until = DateTime.UtcNow.AddSeconds(5);
        while ((helper.Inputs.IsEmpty || helper.SasRequests == 0) && DateTime.UtcNow < until) await Task.Delay(20);
        Assert.False(helper.Inputs.IsEmpty);
        Assert.Equal(1, helper.SasRequests);
        Assert.Contains(SecureDesktopState.Controllable, states);

        cts.Cancel();
        try { await run; } catch { }
        await agent;
        listener.Stop();
    }
}
