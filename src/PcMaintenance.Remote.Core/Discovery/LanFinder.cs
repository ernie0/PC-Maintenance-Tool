using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace PcMaintenance.Remote.Core.Discovery;

/// <summary>在區網上找到的被控端：回應來源位址就是可以連的位址。</summary>
public sealed record LanAgent(string Code, string Name, IPAddress Address, int Port, string Version)
{
    public string DisplayName => $"{Name}（{LanDiscoveryProtocol.FormatCode(Code)}）";
}

/// <summary>
/// 控制端的區網搜尋：對 255.255.255.255、每張網卡所在網段的廣播位址與本機 127.0.0.1 送出查詢（重送幾次以防掉包），
/// 收集逾時前的回覆。指定代碼時找到就提早回傳。只能找到同一個網段（廣播到得了）的電腦。
/// </summary>
public static class LanFinder
{
    private static readonly TimeSpan ResendInterval = TimeSpan.FromMilliseconds(300);
    private const int SendRounds = 3;

    /// <param name="code">要找的 9 碼代碼（可含空白）；null 表示列出所有回應的被控端。</param>
    /// <param name="extraTargets">另外要查詢的位址（測試或跨網段時用）。</param>
    public static async Task<IReadOnlyList<LanAgent>> FindAsync(string? code, TimeSpan timeout,
        int port = LanDiscoveryProtocol.DefaultPort, IEnumerable<IPEndPoint>? extraTargets = null, CancellationToken ct = default)
    {
        string? wanted = code is null ? null : LanDiscoveryProtocol.NormalizeCode(code);
        if (wanted is not null && !LanDiscoveryProtocol.IsValidCode(wanted))
            throw new ArgumentException("代碼應為 9 位數字", nameof(code));

        using var udp = new UdpClient(new IPEndPoint(IPAddress.Any, 0)) { EnableBroadcast = true };
        LanSockets.IgnoreConnectionReset(udp.Client);
        byte[] query = LanDiscoveryProtocol.EncodeQuery(wanted);
        List<IPEndPoint> targets = Targets(port, extraTargets);
        var found = new List<LanAgent>();

        using var window = CancellationTokenSource.CreateLinkedTokenSource(ct);
        window.CancelAfter(timeout);
        Task sending = SendRepeatedlyAsync(udp, query, targets, window.Token);
        try
        {
            while (true)
            {
                UdpReceiveResult received;
                try { received = await udp.ReceiveAsync(window.Token).ConfigureAwait(false); }
                catch (SocketException) { continue; }

                if (!LanDiscoveryProtocol.TryDecodeReply(received.Buffer, out var info)) continue;
                if (wanted is not null && info.Code != wanted) continue;
                // 同一台會從每張網卡、本機位址各回一次，只留第一筆。
                if (found.Any(a => a.Code == info.Code && a.Name == info.Name)) continue;

                found.Add(new LanAgent(info.Code, info.Name, received.RemoteEndPoint.Address, info.Port, info.Version));
                if (wanted is not null) break;
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { /* 時間到 */ }
        finally
        {
            await window.CancelAsync().ConfigureAwait(false);
            try { await sending.ConfigureAwait(false); } catch { /* 收尾 */ }
        }

        return found.OrderBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    private static async Task SendRepeatedlyAsync(UdpClient udp, byte[] query, List<IPEndPoint> targets, CancellationToken ct)
    {
        try
        {
            for (int round = 0; round < SendRounds && !ct.IsCancellationRequested; round++)
            {
                foreach (var target in targets)
                {
                    try { await udp.SendAsync(query, target, ct).ConfigureAwait(false); }
                    catch (SocketException) { /* 例如網卡沒有連線，略過這個位址 */ }
                }
                await Task.Delay(ResendInterval, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
    }

    private static List<IPEndPoint> Targets(int port, IEnumerable<IPEndPoint>? extraTargets)
    {
        var addresses = new List<IPAddress> { IPAddress.Broadcast, IPAddress.Loopback };
        foreach (var nic in SafeInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
            foreach (var unicast in nic.GetIPProperties().UnicastAddresses)
            {
                if (unicast.Address.AddressFamily != AddressFamily.InterNetwork || unicast.IPv4Mask is null) continue;
                byte[] ip = unicast.Address.GetAddressBytes(), mask = unicast.IPv4Mask.GetAddressBytes();
                byte[] broadcast = new byte[4];
                for (int i = 0; i < 4; i++) broadcast[i] = (byte)(ip[i] | ~mask[i]);
                addresses.Add(new IPAddress(broadcast));
            }
        }

        var targets = addresses.Distinct().Select(a => new IPEndPoint(a, port)).ToList();
        if (extraTargets is not null)
            foreach (var t in extraTargets)
                if (!targets.Contains(t)) targets.Add(t);
        return targets;
    }

    private static NetworkInterface[] SafeInterfaces()
    {
        try { return NetworkInterface.GetAllNetworkInterfaces(); }
        catch (NetworkInformationException) { return []; }
    }
}
