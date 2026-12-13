using System.Net;
using System.Net.Sockets;
using PcMaintenance.Remote.Core.Protocol;
using PcMaintenance.Remote.Core.Transport;

namespace PcMaintenance.Remote.Agent.Session;

/// <summary>
/// 被控端的 TCP 監聽器（區網直連）。一次只服務一條連線——同時多個控制端操作同一台會打架，所以依序處理。
/// 每條連線：交握（加密）→ 連線驗證（<see cref="DirectAuth"/>）→ 通過才開始送畫面。
/// 有 <see cref="ConnectionGate"/> 時要密碼與使用者同意；沒有時（主控台測試工具）一律通過。
/// </summary>
public sealed class AgentListener
{
    private readonly IPEndPoint _endpoint;
    private readonly AgentSessionOptions _options;
    private readonly ConnectionGate? _gate;
    private CancellationTokenSource? _currentSession;

    public AgentListener(IPEndPoint endpoint, AgentSessionOptions? options = null, ConnectionGate? gate = null)
    {
        _endpoint = endpoint;
        _options = options ?? new AgentSessionOptions();
        _gate = gate;
    }

    /// <summary>交握完成、驗證碼可顯示時觸發（每條連線一次，驗證之前）。</summary>
    public event Action<string>? VerificationCodeReady;

    /// <summary>驗證通過、開始被遠端操作：(控制端名稱, 驗證碼)。</summary>
    public event Action<string, string>? SessionStarted;

    /// <summary>一條已開始的連線結束。</summary>
    public event Action? SessionEnded;

    /// <summary>實際綁定的本機位址（傳入 port 0 時可用來得知系統配的 port）。</summary>
    public IPEndPoint? BoundEndpoint { get; private set; }

    /// <summary>綁定 port。port 被占用時在這裡丟 <see cref="SocketException"/>，讓呼叫端及早顯示原因。</summary>
    private TcpListener Bind()
    {
        var listener = new TcpListener(_endpoint);
        listener.Start();
        BoundEndpoint = (IPEndPoint)listener.LocalEndpoint;
        return listener;
    }

    /// <summary>被控端使用者按「中斷連線」：結束目前連線，並作廢重連票（對方不能自動接回）。</summary>
    public void EndCurrentSession()
    {
        _gate?.RevokeResume();
        try { _currentSession?.Cancel(); } catch (ObjectDisposedException) { }
    }

    public async Task ListenAsync(CancellationToken ct)
    {
        var listener = Bind();
        try
        {
            while (!ct.IsCancellationRequested)
            {
                using TcpClient client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                TcpKeepAlive.Apply(client.Client);
                try
                {
                    await ServeAsync(client, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
                catch (OperationCanceledException) { throw; }
                catch (Exception) { /* 這條連線出錯就收掉，繼續等下一條 */ }
            }
        }
        catch (OperationCanceledException) { }
        finally { listener.Stop(); }
    }

    private async Task ServeAsync(TcpClient client, CancellationToken ct)
    {
        var link = await SecureSession.HandshakeAsync(client.GetStream(), isInitiator: false, ct).ConfigureAwait(false);
        string remote = (client.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString() ?? "";
        VerificationCodeReady?.Invoke(link.VerificationCode);

        var (request, decision) = await DirectAuth.ServeAsync(link,
            (req, notifyWaiting, token) => _gate is null
                ? Task.FromResult(DirectAuthDecision.Accepted(null))
                : _gate.DecideAsync(req, link.VerificationCode, remote, notifyWaiting, token),
            ct).ConfigureAwait(false);

        if (!decision.Accept)
        {
            link.Dispose();
            return;
        }

        using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _currentSession = sessionCts;
        _gate?.SessionStarted();
        SessionStarted?.Invoke(request?.AdminName ?? "", link.VerificationCode);
        try
        {
            await using var session = new AgentSession(link, _options);
            await session.RunAsync(sessionCts.Token).ConfigureAwait(false);
        }
        finally
        {
            _currentSession = null;
            _gate?.SessionEnded();
            SessionEnded?.Invoke();
        }
    }
}
