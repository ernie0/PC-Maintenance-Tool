using System.IO.Pipes;
using System.Security.Principal;
using PcMaintenance.Remote.Core.Protocol;

namespace PcMaintenance.Remote.Agent.SecureDesktop;

/// <summary>
/// 被控端這一側：連到同一個工作階段裡的安全桌面程式（<see cref="SecureDesktopHelper"/>），
/// 轉送題目與簽章、在安全桌面且有授權時改走它看畫面與操作。沒有安裝被控端服務時連不上，一切照舊。
/// 連上後先確認通道的擁有者是系統帳號：一般程式可以搶先建立同名通道，但無法把擁有者設成系統帳號。
/// </summary>
public sealed class SecureDesktopClient : IAsyncDisposable
{
    private static readonly SecurityIdentifier LocalSystem = new(WellKnownSidType.LocalSystemSid, null);

    private readonly string _pipeName;
    private readonly Func<SecurityIdentifier?, bool> _trustOwner;
    private readonly SemaphoreSlim _write = new(1, 1);
    private readonly CancellationTokenSource _cts = new();
    private NamedPipeClientStream? _pipe;
    private Task? _loop;
    private volatile int _monitor;

    /// <param name="trustOwner">判斷通道擁有者可不可信；預設只接受系統帳號（測試才替換）。</param>
    public SecureDesktopClient(int sessionId, Func<SecurityIdentifier?, bool>? trustOwner = null)
        : this(HelperPipe.PipeName(sessionId), trustOwner) { }

    internal SecureDesktopClient(string pipeName, Func<SecurityIdentifier?, bool>? trustOwner)
    {
        _pipeName = pipeName;
        _trustOwner = trustOwner ?? (owner => owner is not null && owner.Equals(LocalSystem));
    }

    /// <summary>目前連著安全桌面程式。</summary>
    public bool Connected { get; private set; }

    /// <summary>對方目前顯示的是安全桌面。</summary>
    public bool Secure { get; private set; }

    public LeaseState Lease { get; private set; }

    /// <summary>安全桌面而且有授權：鍵盤滑鼠要改送給安全桌面程式。</summary>
    public bool RoutesInput => Connected && Secure && Lease == LeaseState.Granted;

    /// <summary>連線狀態、安全桌面、授權任一有變化。</summary>
    public event Action? StateChanged;

    /// <summary>安全桌面程式出了題目，要轉給控制端簽。</summary>
    public event Action<byte[]>? ChallengeReceived;

    /// <summary>收到一張安全桌面的畫面（<see cref="HelperPipe.EncodeFrame"/> 的完整內容）。</summary>
    public event Action<byte[]>? FrameReceived;

    public void Start() => _loop ??= Task.Run(() => LoopAsync(_cts.Token));

    private async Task LoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var pipe = new NamedPipeClientStream(".", _pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            try
            {
                await pipe.ConnectAsync(500, ct).ConfigureAwait(false);
                if (!_trustOwner(OwnerOf(pipe))) throw new UnauthorizedAccessException("安全桌面通道的擁有者不是系統帳號");
                _pipe = pipe;
                // 先開始讀再寫：對方也可能正在寫，兩邊都先寫會互等對方讀走而卡住。
                var reading = ReadLoopAsync(pipe, ct);
                await SendAsync(HelperMessage.Monitor, HelperPipe.EncodeInt(_monitor)).ConfigureAwait(false);
                SetState(connected: true, Secure, Lease);
                await reading.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException or InvalidDataException) { }
            finally
            {
                _pipe = null;
                await pipe.DisposeAsync().ConfigureAwait(false);
                SetState(connected: false, secure: false, LeaseState.None);
            }
            try { await Task.Delay(2000, ct).ConfigureAwait(false); } catch (OperationCanceledException) { break; }
        }
    }

    private static SecurityIdentifier? OwnerOf(NamedPipeClientStream pipe)
    {
        try { return pipe.GetAccessControl().GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier; }
        catch (Exception ex) when (ex is UnauthorizedAccessException or InvalidOperationException or IOException) { return null; }
    }

    private async Task ReadLoopAsync(Stream pipe, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var msg = await HelperPipe.ReadAsync(pipe, ct).ConfigureAwait(false);
            if (msg is null) return;
            var (kind, payload) = msg.Value;
            switch (kind)
            {
                case HelperMessage.Status when HelperPipe.TryDecodeStatus(payload, out bool secure, out var lease):
                    SetState(connected: true, secure, lease);
                    break;
                case HelperMessage.Challenge when payload.Length == SecureDesktopProtocol.NonceLength:
                    ChallengeReceived?.Invoke(payload);
                    break;
                case HelperMessage.Frame:
                    FrameReceived?.Invoke(payload);
                    break;
            }
        }
    }

    private void SetState(bool connected, bool secure, LeaseState lease)
    {
        if (connected == Connected && secure == Secure && lease == Lease) return;
        (Connected, Secure, Lease) = (connected, secure, lease);
        StateChanged?.Invoke();
    }

    public void SetMonitor(int index)
    {
        _monitor = index;
        _ = SendAsync(HelperMessage.Monitor, HelperPipe.EncodeInt(index));
    }

    /// <summary>把控制端的簽章回覆（<see cref="SecureDesktopProtocol.EncodeProof"/> 的完整內容）轉給安全桌面程式。</summary>
    public Task SendProofAsync(byte[] proof) => SendAsync(HelperMessage.Proof, proof);

    public Task SendInputAsync(InputEvent ev) => SendAsync(HelperMessage.Input, ev.Encode());

    public Task SendSasAsync() => SendAsync(HelperMessage.SendSas, []);

    private async Task SendAsync(HelperMessage kind, byte[] payload)
    {
        if (_pipe is not { } pipe) return;
        try
        {
            await _write.WaitAsync(_cts.Token).ConfigureAwait(false);
            try { await HelperPipe.WriteAsync(pipe, kind, payload, _cts.Token).ConfigureAwait(false); }
            finally { _write.Release(); }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException) { /* 斷線由讀取迴圈處理 */ }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        if (_loop is not null) { try { await _loop.ConfigureAwait(false); } catch { } }
        _cts.Dispose();
    }
}
