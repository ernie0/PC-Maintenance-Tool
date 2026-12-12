using System.Net.Sockets;

namespace PcMaintenance.Remote.Core.Transport;

/// <summary>
/// 連線設定：關掉 Nagle（滑鼠鍵盤即時送出），並開 TCP 保活。
/// 保活讓長時間沒有資料的連線（畫面靜止、舊版被控端）也定期確認對方還在：
/// 網路無聲斷掉（換 Wi-Fi、VPN 重連、NAT 逾時）時約 16 秒內就發現，交給自動重連，
/// 不會一直掛著一條死掉的連線；平常的保活封包也讓路由器、VPN 不會把閒置的連線清掉。
/// </summary>
public static class TcpKeepAlive
{
    public const int IdleSeconds = 10, IntervalSeconds = 2, Probes = 3;

    public static void Apply(Socket socket)
    {
        socket.NoDelay = true;
        try
        {
            socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, IdleSeconds);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, IntervalSeconds);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, Probes);
        }
        catch (SocketException) { /* 系統不支援調整時用預設值，只是發現斷線比較慢 */ }
        catch (PlatformNotSupportedException) { }
    }
}
