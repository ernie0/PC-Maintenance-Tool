using System.Text.Json;
using PcMaintenance.Remote.Core.Transport;

namespace PcMaintenance.Remote.Core.Protocol;

/// <summary>區網直連時，控制端在交握完成、開始收畫面之前送出的連線驗證。</summary>
public sealed record DirectAuthRequest
{
    public int Version { get; init; } = 1;

    /// <summary>顯示在被控端「允許／拒絕」提示上的控制端名稱。</summary>
    public string AdminName { get; init; } = "";

    /// <summary>被控端視窗上的一次性密碼；用重連票時為 null。</summary>
    public string? Password { get; init; }

    /// <summary>上次驗證通過時被控端發的重連票：斷線後短時間內自動重連，免密碼、免再按允許。</summary>
    public string? ResumeTicket { get; init; }
}

public static class DirectAuthStatus
{
    /// <summary>密碼正確，正在等被控端的使用者按「允許」。</summary>
    public const string Waiting = "waiting";
    public const string Accepted = "accepted";
    public const string Rejected = "rejected";
}

public sealed record DirectAuthResponse
{
    public required string Status { get; init; }
    public string? Reason { get; init; }
    public string? ResumeTicket { get; init; }
}

/// <summary>被控端對一次連線驗證的決定。</summary>
public sealed record DirectAuthDecision
{
    public required bool Accept { get; init; }
    public string? Reason { get; init; }
    public string? ResumeTicket { get; init; }

    public static DirectAuthDecision Accepted(string? resumeTicket) => new() { Accept = true, ResumeTicket = resumeTicket };
    public static DirectAuthDecision Rejected(string reason) => new() { Accept = false, Reason = reason };
}

/// <summary>
/// 控制端驗證的結果。<see cref="PendingFrame"/> 不為 null 時，表示對方是不驗證的舊版被控端（0.1.0），
/// 交握後直接送來畫面資料，這個框要交回呼叫端照常處理。
/// </summary>
public sealed record DirectAuthOutcome(string? ResumeTicket, (FrameType Type, byte[] Payload)? PendingFrame);

/// <summary>被控端拒絕連線（密碼錯誤、對方按拒絕、重連票失效等），<see cref="Exception.Message"/> 是給使用者看的原因。</summary>
public sealed class DirectAuthRejectedException(string reason) : Exception(reason);

/// <summary>
/// 區網直連的連線驗證流程。加密通道（<see cref="SecureSession"/>）建立後：
/// 控制端送一個 <see cref="FrameType.Auth"/> 框（<see cref="DirectAuthRequest"/>），
/// 被控端可先回 0 到多次「等待」，最後回「通過」（附重連票）或「拒絕」（附原因），通過後才開始送畫面。
/// 密碼只在加密通道內傳送，旁聽的人看不到。
/// </summary>
public static class DirectAuth
{
    /// <summary>被控端等控制端送出驗證框的時限；舊版控制端不會送，逾時就拒絕。</summary>
    public static readonly TimeSpan FirstFrameTimeout = TimeSpan.FromSeconds(15);

    private const int MaxPayload = 4096;
    private static readonly JsonSerializerOptions Options = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public delegate Task<DirectAuthDecision> Decider(DirectAuthRequest request, Func<Task> notifyWaiting, CancellationToken ct);

    public static byte[] EncodeRequest(DirectAuthRequest request) => JsonSerializer.SerializeToUtf8Bytes(request, Options);

    public static byte[] EncodeResponse(DirectAuthResponse response) => JsonSerializer.SerializeToUtf8Bytes(response, Options);

    public static bool TryDecodeRequest(byte[] payload, out DirectAuthRequest request) => TryDecode(payload, out request);

    public static bool TryDecodeResponse(byte[] payload, out DirectAuthResponse response) => TryDecode(payload, out response);

    /// <summary>控制端：送出驗證要求並等到結果。被控端回「等待」時呼叫 onWaiting。被拒時丟 <see cref="DirectAuthRejectedException"/>。</summary>
    public static async Task<DirectAuthOutcome> AuthenticateAsync(ISecureLink link, DirectAuthRequest request,
        Action? onWaiting = null, CancellationToken ct = default)
    {
        await link.SendAsync(FrameType.Auth, EncodeRequest(request), ct).ConfigureAwait(false);
        while (true)
        {
            var frame = await link.ReceiveAsync(ct).ConfigureAwait(false)
                ?? throw new DirectAuthRejectedException("對方在驗證完成前關閉了連線");

            if (frame.Type != FrameType.Auth) return new DirectAuthOutcome(null, frame);

            if (!TryDecodeResponse(frame.Payload, out var response))
                throw new DirectAuthRejectedException("被控端的回應無法解析");

            switch (response.Status)
            {
                case DirectAuthStatus.Waiting:
                    onWaiting?.Invoke();
                    continue;
                case DirectAuthStatus.Accepted:
                    return new DirectAuthOutcome(response.ResumeTicket, null);
                default:
                    throw new DirectAuthRejectedException(response.Reason ?? "被控端拒絕連線");
            }
        }
    }

    /// <summary>
    /// 被控端：等控制端的驗證框（限時 <see cref="FirstFrameTimeout"/>），交給 decide 決定，再把結果回給控制端。
    /// 回傳控制端的要求（沒收到為 null）與決定；決定為拒絕時呼叫端應關閉連線。
    /// </summary>
    public static async Task<(DirectAuthRequest? Request, DirectAuthDecision Decision)> ServeAsync(
        ISecureLink link, Decider decide, CancellationToken ct = default, TimeSpan? firstFrameTimeout = null)
    {
        DirectAuthRequest? request = null;
        using (var firstFrame = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            firstFrame.CancelAfter(firstFrameTimeout ?? FirstFrameTimeout);
            try
            {
                var frame = await link.ReceiveAsync(firstFrame.Token).ConfigureAwait(false);
                if (frame is { Type: FrameType.Auth } f && TryDecodeRequest(f.Payload, out var decoded)) request = decoded;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        }

        if (request is null)
        {
            var tooOld = DirectAuthDecision.Rejected("控制端沒有送出驗證，請把電腦維護工具更新到新版");
            try { await SendDecisionAsync(link, tooOld, ct).ConfigureAwait(false); } catch { /* 對方可能已斷線 */ }
            return (null, tooOld);
        }

        var decision = await decide(request,
            () => link.SendAsync(FrameType.Auth, EncodeResponse(new DirectAuthResponse { Status = DirectAuthStatus.Waiting }), ct),
            ct).ConfigureAwait(false);
        await SendDecisionAsync(link, decision, ct).ConfigureAwait(false);
        return (request, decision);
    }

    private static Task SendDecisionAsync(ISecureLink link, DirectAuthDecision decision, CancellationToken ct) =>
        link.SendAsync(FrameType.Auth, EncodeResponse(decision.Accept
            ? new DirectAuthResponse { Status = DirectAuthStatus.Accepted, ResumeTicket = decision.ResumeTicket }
            : new DirectAuthResponse { Status = DirectAuthStatus.Rejected, Reason = decision.Reason }), ct);

    private static bool TryDecode<T>(byte[] payload, out T value) where T : class
    {
        value = null!;
        if (payload.Length == 0 || payload.Length > MaxPayload) return false;
        try
        {
            value = JsonSerializer.Deserialize<T>(payload, Options)!;
            return value is not null;
        }
        catch (JsonException) { return false; }
    }
}
