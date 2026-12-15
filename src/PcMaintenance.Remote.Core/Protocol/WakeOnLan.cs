using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace PcMaintenance.Remote.Core.Protocol;

/// <summary>
/// 網路喚醒（Wake-on-LAN）：對區網廣播「魔術封包」（6 個 0xFF 加上目標網路卡位址重複 16 次），
/// 讓關機或睡眠中、網路卡有開喚醒功能的電腦開機。只在同一個區網有效；對方 BIOS 與網路卡要先開啟喚醒。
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
    /// 回傳送出的封包數；一張都送不出去時為 0。
    /// </summary>
    public static async Task<int> SendAsync(IEnumerable<string> macs, CancellationToken ct = default)
    {
        var packets = macs.Where(IsValidMac).Select(Normalize).Distinct().Select(BuildMagicPacket).ToList();
        if (packets.Count == 0) return 0;

        int sent = 0;
        foreach (var (local, broadcast) in LocalIPv4Networks())
        {
            using var udp = new UdpClient(AddressFamily.InterNetwork) { EnableBroadcast = true };
            try { udp.Client.Bind(new IPEndPoint(local, 0)); }
            catch (SocketException) { continue; }
            foreach (var target in new[] { IPAddress.Broadcast, broadcast }.Distinct())
                foreach (var packet in packets)
                    for (int i = 0; i < 2; i++)
                    {
                        try { await udp.SendAsync(packet, new IPEndPoint(target, Port), ct).ConfigureAwait(false); sent++; }
                        catch (SocketException) { /* 這張網卡送不出去，換下一張 */ }
                    }
        }
        return sent;
    }

    /// <summary>啟用中、非回送的 IPv4 位址與其網段廣播位址。</summary>
    private static IEnumerable<(IPAddress Local, IPAddress Broadcast)> LocalIPv4Networks()
    {
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
            foreach (var unicast in nic.GetIPProperties().UnicastAddresses)
            {
                if (unicast.Address.AddressFamily != AddressFamily.InterNetwork || unicast.IPv4Mask is null) continue;
                yield return (unicast.Address, DirectedBroadcast(unicast.Address, unicast.IPv4Mask));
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
