using System.Net;
using System.Net.Sockets;

namespace PcMaintenance.Remote.Core.Discovery;

/// <summary>
/// 被控端的區網搜尋回應器：在 UDP port 等控制端的查詢，查詢沒指定代碼、或代碼和自己相同時，
/// 單點回覆 <see cref="LanAgentInfo"/>。每秒最多回 50 次，避免被拿來放大流量。
/// </summary>
public sealed class LanResponder(Func<LanAgentInfo> describe, IPAddress? bindAddress = null, int port = LanDiscoveryProtocol.DefaultPort) : IDisposable
{
    private const int MaxRepliesPerSecond = 50;
    private UdpClient? _udp;

    /// <summary>實際綁定的 port（傳入 0 時由系統配）。</summary>
    public int BoundPort { get; private set; }

    /// <summary>綁定 port。port 被占用時在這裡丟 <see cref="SocketException"/>，讓呼叫端及早顯示原因。</summary>
    public void Start()
    {
        if (_udp is not null) return;
        var udp = new UdpClient(AddressFamily.InterNetwork);
        try
        {
            LanSockets.IgnoreConnectionReset(udp.Client);
            udp.Client.Bind(new IPEndPoint(bindAddress ?? IPAddress.Any, port));
        }
        catch
        {
            udp.Dispose();
            throw;
        }
        _udp = udp;
        BoundPort = ((IPEndPoint)udp.Client.LocalEndPoint!).Port;
    }

    public async Task RunAsync(CancellationToken ct)
    {
        Start();
        var udp = _udp!;
        long windowStart = Environment.TickCount64;
        int replies = 0;

        while (!ct.IsCancellationRequested)
        {
            UdpReceiveResult received;
            try { received = await udp.ReceiveAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException) { continue; }

            if (!LanDiscoveryProtocol.TryDecodeQuery(received.Buffer, out string? wanted)) continue;
            LanAgentInfo me = describe();
            if (wanted is not null && wanted != me.Code) continue;

            long now = Environment.TickCount64;
            if (now - windowStart >= 1000) { windowStart = now; replies = 0; }
            if (++replies > MaxRepliesPerSecond) continue;

            try { await udp.SendAsync(LanDiscoveryProtocol.EncodeReply(me), received.RemoteEndPoint, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
            catch (SocketException) { }
        }
    }

    public void Dispose() => _udp?.Dispose();
}

internal static class LanSockets
{
    // Windows 上 UDP 送到沒人聽的 port 會收到 ICMP，下一次接收就丟 10054（WSAECONNRESET）；關掉這個行為。
    private const int SioUdpConnReset = -1744830452;

    public static void IgnoreConnectionReset(Socket socket)
    {
        if (!OperatingSystem.IsWindows()) return;
        try { socket.IOControl(SioUdpConnReset, [0, 0, 0, 0], null); } catch (SocketException) { }
    }
}
