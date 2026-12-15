using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace PcMaintenance.Remote.Agent.Session;

/// <summary>這台電腦可以給對方連的一個位址，與它所屬的網路介面名稱（例如「乙太網路」「Wi-Fi」「Tailscale」）。</summary>
public sealed record LocalAddress(IPAddress Address, string InterfaceName);

/// <summary>
/// 列出被控端視窗要顯示的「這台的 IP」：對方用代碼搜尋不到（不同網段、經 VPN）時，改用這些位址直接連。
/// 只列啟用中的 IPv4；濾掉本機回送、169.254（沒拿到位址）與 Hyper-V、WSL、VMware 等虛擬交換器——
/// 那些位址只在這台電腦裡面有效，給對方只會連不上。VPN（Tailscale、WireGuard、OpenVPN 等）保留。
/// 實體網卡排前面，其他（VPN）排後面。
/// </summary>
public static class LocalAddresses
{
    /// <summary>一個網路介面上的一個位址（從系統讀出、還沒篩選）。</summary>
    public sealed record Candidate(string Name, string Description, OperationalStatus Status, NetworkInterfaceType Type, IPAddress Address);

    private static readonly string[] VirtualSwitchMarkers =
        ["Hyper-V", "vEthernet", "VMware", "VirtualBox", "Docker", "WSL", "Loopback"];

    public static IReadOnlyList<LocalAddress> Current()
    {
        var candidates = new List<Candidate>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                IPInterfaceProperties props;
                try { props = nic.GetIPProperties(); }
                catch (NetworkInformationException) { continue; }
                foreach (var unicast in props.UnicastAddresses)
                    candidates.Add(new Candidate(nic.Name, nic.Description, nic.OperationalStatus, nic.NetworkInterfaceType, unicast.Address));
            }
        }
        catch (NetworkInformationException) { /* 讀不到就當沒有 */ }
        return Select(candidates);
    }

    public static IReadOnlyList<LocalAddress> Select(IEnumerable<Candidate> candidates) =>
        candidates
            .Where(c => c.Status == OperationalStatus.Up
                        && c.Type != NetworkInterfaceType.Loopback
                        && c.Address.AddressFamily == AddressFamily.InterNetwork
                        && !IPAddress.IsLoopback(c.Address)
                        && !IsLinkLocal(c.Address)
                        && !IsVirtualSwitch(c))
            .OrderBy(c => IsPhysical(c.Type) ? 0 : 1)
            .ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase) // 不隨電腦語系改變順序
            .Select(c => new LocalAddress(c.Address, c.Name))
            .DistinctBy(a => a.Address)
            .ToList();

    private static bool IsLinkLocal(IPAddress address)
    {
        byte[] b = address.GetAddressBytes();
        return b[0] == 169 && b[1] == 254;
    }

    private static bool IsVirtualSwitch(Candidate c) =>
        VirtualSwitchMarkers.Any(m => c.Description.Contains(m, StringComparison.OrdinalIgnoreCase)
                                      || c.Name.Contains(m, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// 這個 IP 是不是這台電腦網卡上的位址（含 VPN，不含本機回送）。安全桌面用來確認控制端是直接連到這台。
    /// IPv6 只比位址本身、不比介面編號（兩端看到的介面編號不同）。
    /// </summary>
    public static bool IsThisComputer(string address)
    {
        if (!IPAddress.TryParse(address, out var ip) || IPAddress.IsLoopback(ip)) return false;
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        byte[] wanted = ip.GetAddressBytes();
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .SelectMany(nic => nic.GetIPProperties().UnicastAddresses)
                .Any(u => u.Address.GetAddressBytes().AsSpan().SequenceEqual(wanted));
        }
        catch (NetworkInformationException) { return false; }
    }

    /// <summary>
    /// 實體網路卡（有線、Wi-Fi）的位址，網路喚醒用。不看目前有沒有連線（關機前常用的那張網卡也要列）；
    /// 濾掉虛擬交換器與 VPN。有線網卡排前面（網路喚醒多半只有有線網卡支援）。
    /// </summary>
    public static IReadOnlyList<string> PhysicalMacAddresses()
    {
        var result = new List<(bool Wired, string Mac)>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (!IsPhysical(nic.NetworkInterfaceType)) continue;
                var candidate = new Candidate(nic.Name, nic.Description, nic.OperationalStatus, nic.NetworkInterfaceType, IPAddress.None);
                if (IsVirtualSwitch(candidate)) continue;
                string mac = Core.Protocol.WakeOnLan.Normalize(nic.GetPhysicalAddress().ToString());
                if (Core.Protocol.WakeOnLan.IsValidMac(mac)) result.Add((nic.NetworkInterfaceType != NetworkInterfaceType.Wireless80211, mac));
            }
        }
        catch (NetworkInformationException) { /* 讀不到就當沒有 */ }
        return result.OrderByDescending(r => r.Wired).Select(r => r.Mac).Distinct().ToList();
    }

    private static bool IsPhysical(NetworkInterfaceType type) =>
        type is NetworkInterfaceType.Ethernet or NetworkInterfaceType.GigabitEthernet or NetworkInterfaceType.FastEthernetT
            or NetworkInterfaceType.FastEthernetFx or NetworkInterfaceType.Wireless80211;
}
