using System.Collections.Concurrent;
using System.IO.Pipes;
using PcMaintenance.Remote.Agent.SecureDesktop;
using PcMaintenance.Remote.Core.Crypto;
using PcMaintenance.Remote.Core.Protocol;

namespace PcMaintenance.Remote.Agent.Tests;

/// <summary>
/// 測試用的安全桌面程式：以目前帳號開一條本機通道，照真的程式一樣出題、用真的 <see cref="SecureDesktopGrant"/> 驗證，
/// 通過後回報「安全桌面＋已授權」並定時送畫面；記下收到的鍵盤滑鼠與 Ctrl+Alt+Del。不碰真的安全桌面。
/// </summary>
internal sealed class FakeSecureDesktopHelper : IAsyncDisposable
{
    private readonly NamedPipeServerStream _server;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _run;
    private readonly SemaphoreSlim _write = new(1, 1);

    public FakeSecureDesktopHelper(SecureDesktopGrant grant)
    {
        Grant = grant;
        _server = new NamedPipeServerStream(PipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        _run = Task.Run(RunAsync);
    }

    public string PipeName { get; } = "PcMaintRemoteAssist.Test." + Guid.NewGuid().ToString("N");
    public SecureDesktopGrant Grant { get; }
    public TaskCompletionSource<LeaseState> ProofResult { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public ConcurrentQueue<InputEvent> Inputs { get; } = new();
    public int SasRequests;
    public int FramesSent;

    private async Task SendAsync(HelperMessage kind, byte[] payload)
    {
        await _write.WaitAsync(_cts.Token);
        try { await HelperPipe.WriteAsync(_server, kind, payload, _cts.Token); }
        finally { _write.Release(); }
    }

    private async Task RunAsync()
    {
        var ct = _cts.Token;
        try
        {
            await _server.WaitForConnectionAsync(ct);
            await SendAsync(HelperMessage.Challenge, Grant.NewChallenge());
            while (!ct.IsCancellationRequested)
            {
                var msg = await HelperPipe.ReadAsync(_server, ct);
                if (msg is null) return;
                var (kind, payload) = msg.Value;
                switch (kind)
                {
                    case HelperMessage.Proof:
                        var result = Grant.Verify(payload);
                        await SendAsync(HelperMessage.Status, HelperPipe.EncodeStatus(secure: true, result));
                        ProofResult.TrySetResult(result);
                        if (result == LeaseState.Granted) _ = Task.Run(FramePumpAsync);
                        break;
                    case HelperMessage.Input:
                        if (Grant.Active && InputEvent.TryDecode(payload, out var ev)) Inputs.Enqueue(ev);
                        break;
                    case HelperMessage.SendSas:
                        if (Grant.Active) Interlocked.Increment(ref SasRequests);
                        break;
                }
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException) { }
    }

    /// <summary>每 100 毫秒送一張 640×480 的灰色畫面（像 UAC 的暗背景）。</summary>
    private async Task FramePumpAsync()
    {
        const int w = 640, h = 480;
        byte[] nv12 = new byte[Capture.Nv12Converter.RequiredSize(w, h)];
        Array.Fill(nv12, (byte)90, 0, w * h);
        Array.Fill(nv12, (byte)128, w * h, nv12.Length - w * h);
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                await SendAsync(HelperMessage.Frame, HelperPipe.EncodeFrame(w, h, nv12));
                Interlocked.Increment(ref FramesSent);
                await Task.Delay(100, _cts.Token);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException) { }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        try { await _run; } catch { }
        await _server.DisposeAsync();
        _cts.Dispose();
    }
}

internal sealed class AllowPaired(params string[] fingerprints) : IPairedControllers
{
    public bool Locked => true;
    public bool IsPaired(string fingerprint) => fingerprints.Contains(fingerprint, StringComparer.OrdinalIgnoreCase);
}

/// <summary>被控端與安全桌面程式之間的本機通道：擁有者把關、轉送題目與簽章、授權後才轉送鍵盤滑鼠。</summary>
public class SecureDesktopClientTests
{
    private const string Target = "192.0.2.10";

    private static async Task WaitUntil(Func<bool> condition, string what)
    {
        var until = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            if (DateTime.UtcNow > until) throw new TimeoutException("等不到：" + what);
            await Task.Delay(20);
        }
    }

    [Fact]
    public async Task A_pipe_not_owned_by_the_system_account_is_never_used()
    {
        using var id = ControllerIdentity.Create();
        await using var helper = new FakeSecureDesktopHelper(new SecureDesktopGrant(new AllowPaired(id.Fingerprint), _ => true));
        await using var client = new SecureDesktopClient(helper.PipeName, trustOwner: null); // 正式的判斷：只認系統帳號
        int challenges = 0;
        client.ChallengeReceived += _ => Interlocked.Increment(ref challenges);
        client.Start();

        await Task.Delay(1500);
        Assert.False(client.Connected);
        Assert.Equal(0, challenges);
    }

    [Fact]
    public async Task After_the_controller_answers_input_and_ctrl_alt_del_go_to_the_secure_desktop()
    {
        using var id = ControllerIdentity.Create();
        await using var helper = new FakeSecureDesktopHelper(new SecureDesktopGrant(new AllowPaired(id.Fingerprint), a => a == Target));
        await using var client = new SecureDesktopClient(helper.PipeName, trustOwner: _ => true);
        var challenge = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.ChallengeReceived += nonce => challenge.TrySetResult(nonce);
        client.Start();

        byte[] nonce = await challenge.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(client.RoutesInput); // 還沒授權
        await client.SendProofAsync(SecureDesktopProtocol.EncodeProof(nonce, id.PublicKey, Target, id.SignSecureDesktop(nonce, Target)));
        Assert.Equal(LeaseState.Granted, await helper.ProofResult.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        await WaitUntil(() => client.RoutesInput, "授權後改走安全桌面");

        await client.SendInputAsync(InputEvent.KeyDown(0x1C)); // Enter
        await client.SendSasAsync();
        await WaitUntil(() => helper.Inputs.Count == 1 && helper.SasRequests == 1, "鍵盤與 Ctrl+Alt+Del 送到安全桌面程式");
    }
}
