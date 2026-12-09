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

    private static bool IsPhysical(NetworkInterfaceType type) =>
        type is NetworkInterfaceType.Ethernet or NetworkInterfaceType.GigabitEthernet or NetworkInterfaceType.FastEthernetT
            or NetworkInterfaceType.FastEthernetFx or NetworkInterfaceType.Wireless80211;
}
