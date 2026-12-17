using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace PcMaintenance.Remote.Core.Protocol;

/// <summary>
/// 網路喚醒（Wake-on-LAN）：對區網廣播「魔術封包」（6 個 0xFF 加上目標網路卡位址重複 16 次），
/// 讓關機或睡眠中、網路卡有開喚醒功能的電腦開機。同一個區網最可靠；對方 BIOS 與網路卡要先開啟喚醒。
/// 對方在別的網段時，另外直接送給上次連線的位址與該網段的廣播位址，能不能到要看路由器設定（盡力而為）。
/// </summary>
public static class WakeOnLan
{
    public const int Port = 9;

    /// <summary>12 碼十六進位（可含 - 或 : 分隔），而且不是全 0 或全 F。</summary>
    public static bool IsValidMac(string? mac)
    {
        string normalized = Normalize(mac);
        return normalized.Length == 12 && normalized.All(Uri.IsHexDigit)
            && normalized != "000000000000" && normalized != "FFFFFFFFFFFF";
    }

    /// <summary>去掉分隔符號並轉大寫。</summary>
    public static string Normalize(string? mac) =>
        new((mac ?? "").Where(c => c is not ('-' or ':' or ' ' or '.')).Select(char.ToUpperInvariant).ToArray());

    public static byte[] BuildMagicPacket(string mac)
    {
        if (!IsValidMac(mac)) throw new ArgumentException("網路卡位址格式不對", nameof(mac));
        byte[] address = Convert.FromHexString(Normalize(mac));
        byte[] packet = new byte[6 + 16 * 6];
        Array.Fill(packet, (byte)0xFF, 0, 6);
        for (int i = 0; i < 16; i++) address.CopyTo(packet, 6 + i * 6);
        return packet;
    }

    /// <summary>
    /// 從這台電腦每張啟用中的 IPv4 網路卡，向全區廣播與該網段的廣播位址送出魔術封包（各送兩次，UDP 可能掉）。
    /// <paramref name="lastHost"/> 是上次連線的 IPv4 位址；它不在這台的任何網段時，另外直接送給它與它所在 /24 網段的廣播位址。
    /// 回傳送出的封包數；一張都送不出去時為 0。
    /// </summary>
    public static async Task<int> SendAsync(IEnumerable<string> macs, string? lastHost = null, CancellationToken ct = default)
    {
        var packets = macs.Where(IsValidMac).Select(Normalize).Distinct().Select(BuildMagicPacket).ToList();
        if (packets.Count == 0) return 0;

        var networks = LocalIPv4Networks().ToList();
        int sent = 0;
        foreach (var (local, mask) in networks)
        {
            using var udp = new UdpClient(AddressFamily.InterNetwork) { EnableBroadcast = true };
            try { udp.Client.Bind(new IPEndPoint(local, 0)); }
            catch (SocketException) { continue; }
            sent += await SendEachAsync(udp, new[] { IPAddress.Broadcast, DirectedBroadcast(local, mask) }.Distinct(), packets, ct).ConfigureAwait(false);
        }

        if (IPAddress.TryParse(lastHost?.Trim(), out var host))
        {
            var remote = RemoteTargets(host, networks);
            if (remote.Count > 0)
            {
                using var udp = new UdpClient(AddressFamily.InterNetwork) { EnableBroadcast = true };
                sent += await SendEachAsync(udp, remote, packets, ct).ConfigureAwait(false);
            }
        }
        return sent;
    }

    /// <summary>
    /// 對方在別的網段時要多送的目的地：對方位址本身（路由器還記得它的網路卡位址時送得到），
    /// 以及它所在 /24 網段的廣播位址（路由器有開轉送網段廣播時送得到）。對方在這台的網段內、或不是一般單點位址時為空。
    /// </summary>
    public static IReadOnlyList<IPAddress> RemoteTargets(IPAddress host, IEnumerable<(IPAddress Local, IPAddress Mask)> localNetworks)
    {
        if (host.AddressFamily != AddressFamily.InterNetwork) return [];
        byte[] h = host.GetAddressBytes();
        bool special = IPAddress.IsLoopback(host) || h[0] == 0 || h[0] >= 224 || h[3] is 0 or 255 || (h[0] == 169 && h[1] == 254);
        if (special) return [];
        foreach (var (local, mask) in localNetworks)
            if (DirectedBroadcast(local, mask).Equals(DirectedBroadcast(host, mask))) return [];
        return [host, new IPAddress([h[0], h[1], h[2], 255])];
    }

    private static async Task<int> SendEachAsync(UdpClient udp, IEnumerable<IPAddress> targets, List<byte[]> packets, CancellationToken ct)
    {
        int sent = 0;
        foreach (var target in targets)
            foreach (var packet in packets)
                for (int i = 0; i < 2; i++)
                {
                    try { await udp.SendAsync(packet, new IPEndPoint(target, Port), ct).ConfigureAwait(false); sent++; }
                    catch (SocketException) { /* 這個目的地送不出去，換下一個 */ }
                }
        return sent;
    }

    /// <summary>啟用中、非回送的 IPv4 位址與其子網路遮罩。</summary>
    private static IEnumerable<(IPAddress Local, IPAddress Mask)> LocalIPv4Networks()
    {
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
            foreach (var unicast in nic.GetIPProperties().UnicastAddresses)
            {
                if (unicast.Address.AddressFamily != AddressFamily.InterNetwork || unicast.IPv4Mask is null) continue;
                yield return (unicast.Address, unicast.IPv4Mask);
            }
        }
    }

    public static IPAddress DirectedBroadcast(IPAddress address, IPAddress mask)
    {
        byte[] a = address.GetAddressBytes(), m = mask.GetAddressBytes();
        byte[] b = new byte[4];
        for (int i = 0; i < 4; i++) b[i] = (byte)(a[i] | ~m[i]);
        return new IPAddress(b);
    }
}
