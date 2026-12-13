using System.Net;
using System.Net.Sockets;
using PcMaintenance.Remote.Agent.Session;
using PcMaintenance.Remote.Core.Crypto;
using PcMaintenance.Remote.Core.Protocol;
using PcMaintenance.Remote.Core.Transport;

namespace PcMaintenance.Remote.Agent.Tests;

/// <summary>
/// 無人值守的完整連線驗證：真的做 ECDH 交握，控制端用身分私鑰簽通道綁定值，
/// 被控端經 ConnectionGate＋UnattendedStore 判斷。驗證整條線（簽章→驗章→配對→密碼）串得起來。
/// </summary>
public sealed class UnattendedHandshakeTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), "pcm-hs-" + Guid.NewGuid().ToString("N") + ".json");

    public void Dispose() { try { File.Delete(_path); } catch { } }

    private async Task<(DirectAuthDecision agentDecision, DirectAuthOutcome? controllerOutcome, Exception? controllerError, UnattendedStore store)>
        RunAsync(UnattendedStore store, Func<ISecureLink, DirectAuthRequest> buildRequest, bool consentReturns = false)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var gate = new ConnectionGate((_, _) => Task.FromResult(consentReturns), unattended: store);

        var agentTask = Task.Run(async () =>
        {
            using TcpClient server = await listener.AcceptTcpClientAsync();
            using var link = await SecureSession.HandshakeAsync(server.GetStream(), isInitiator: false);
            var (_, decision) = await DirectAuth.ServeAsync(link,
                (req, notify, t) => gate.DecideAsync(req, link.VerificationCode, "127.0.0.1", notify, t, link.ChannelBinding));
            return decision;
        });

        var controllerTask = Task.Run(async () =>
        {
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(IPAddress.Loopback, port);
            using var link = await SecureSession.HandshakeAsync(tcp.GetStream(), isInitiator: true);
            return await DirectAuth.AuthenticateAsync(link, buildRequest(link));
        });

        DirectAuthDecision decision = await agentTask;
        DirectAuthOutcome? outcome = null;
        Exception? error = null;
        try { outcome = await controllerTask; }
        catch (Exception ex) { error = ex; }
        listener.Stop();
        return (decision, outcome, error, store);
    }

    private UnattendedStore ReadyStore(ComputerKind kind = ComputerKind.Employee, bool openPairing = true)
    {
        var store = new UnattendedStore(_path);
        store.SetEnabled(true);
        store.SetPassword("工地-A1 密碼");
        store.SetComputerKind(kind);
        store.SetAllowNewPairing(openPairing);
        return store;
    }

    [Fact]
    public async Task A_paired_controller_with_the_fixed_password_connects_without_consent()
    {
        using var id = ControllerIdentity.Create();
        var (decision, outcome, error, store) = await RunAsync(ReadyStore(),
            link => new DirectAuthRequest
            {
                AdminName = "資訊人員甲",
                UnattendedPassword = "工地-A1 密碼",
                ControllerPublicKey = id.PublicKey,
                ControllerSignature = id.SignChannel(link.ChannelBinding),
            });

        Assert.True(decision.Accept);
        Assert.True(decision.Unattended);
        Assert.True(decision.ShowIndicator);         // 員工電腦
        Assert.Null(error);
        Assert.NotNull(outcome);
        Assert.False(string.IsNullOrEmpty(outcome!.ResumeTicket));  // 有拿到重連票
        var paired = Assert.Single(store.Current.Paired);
        Assert.Equal(id.Fingerprint, paired.Fingerprint);
    }

    [Fact]
    public async Task Unmanned_computer_accepts_but_does_not_flag_the_indicator()
    {
        using var id = ControllerIdentity.Create();
        var (decision, _, _, _) = await RunAsync(ReadyStore(ComputerKind.Unmanned),
            link => new DirectAuthRequest
            {
                AdminName = "資訊人員",
                UnattendedPassword = "工地-A1 密碼",
                ControllerPublicKey = id.PublicKey,
                ControllerSignature = id.SignChannel(link.ChannelBinding),
            });

        Assert.True(decision.Accept);
        Assert.True(decision.Unattended);
        Assert.False(decision.ShowIndicator);
    }

    [Fact]
    public async Task A_wrong_fixed_password_is_rejected()
    {
        using var id = ControllerIdentity.Create();
        var (decision, outcome, error, store) = await RunAsync(ReadyStore(),
            link => new DirectAuthRequest
            {
                AdminName = "資訊人員",
                UnattendedPassword = "錯的密碼",
                ControllerPublicKey = id.PublicKey,
                ControllerSignature = id.SignChannel(link.ChannelBinding),
            });

        Assert.False(decision.Accept);
        Assert.Null(outcome);
        Assert.IsType<DirectAuthRejectedException>(error ?? new Exception());
        Assert.Empty(store.Current.Paired);
    }

    [Fact]
    public async Task An_unpaired_controller_is_rejected_when_pairing_is_closed()
    {
        var store = ReadyStore(openPairing: false);
        using var id = ControllerIdentity.Create();
        var (decision, _, error, _) = await RunAsync(store,
            link => new DirectAuthRequest
            {
                AdminName = "陌生電腦",
                UnattendedPassword = "工地-A1 密碼",
                ControllerPublicKey = id.PublicKey,
                ControllerSignature = id.SignChannel(link.ChannelBinding),
            });

        Assert.False(decision.Accept);
        Assert.NotNull(error);
        Assert.Contains("配對", error!.Message);
    }

    [Fact]
    public async Task A_forged_signature_from_a_stolen_public_key_is_rejected()
    {
        // 側錄到別人的身分公鑰，但沒有對應私鑰 → 只能亂簽，驗不過。
        using var victim = ControllerIdentity.Create();
        using var attacker = ControllerIdentity.Create();
        var (decision, _, error, _) = await RunAsync(ReadyStore(),
            link => new DirectAuthRequest
            {
                AdminName = "冒用者",
                UnattendedPassword = "工地-A1 密碼",
                ControllerPublicKey = victim.PublicKey,                 // 送受害者的公鑰
                ControllerSignature = attacker.SignChannel(link.ChannelBinding), // 用自己的私鑰亂簽
            });

        Assert.False(decision.Accept);
        Assert.NotNull(error);
        Assert.Contains("身分", error!.Message);
    }
}
