using System.Net;
using System.Net.NetworkInformation;
using PcMaintenance.Remote.Agent.Session;
using static PcMaintenance.Remote.Agent.Session.LocalAddresses;

namespace PcMaintenance.Remote.Agent.Tests;

public class LocalAddressesTests
{
    private static Candidate Nic(string name, string description, string ip,
        NetworkInterfaceType type = NetworkInterfaceType.Ethernet, OperationalStatus status = OperationalStatus.Up) =>
        new(name, description, status, type, IPAddress.Parse(ip));

    [Fact]
    public void Keeps_lan_wifi_and_vpn_and_lists_physical_first()
    {
        var result = Select([
            Nic("Tailscale", "Tailscale Tunnel", "100.101.102.103", NetworkInterfaceType.Unknown),
            Nic("乙太網路", "Realtek PCIe GbE Family Controller", "192.168.1.20"),
            Nic("Wi-Fi", "Intel Wi-Fi 6", "10.0.0.5", NetworkInterfaceType.Wireless80211),
            Nic("區域連線", "WireGuard Tunnel", "10.8.0.2", NetworkInterfaceType.Unknown),
        ]);

        Assert.Equal(["Wi-Fi", "乙太網路", "Tailscale", "區域連線"], result.Select(a => a.InterfaceName));
    }

    [Fact]
    public void Drops_virtual_switches_loopback_link_local_ipv6_and_down_interfaces()
    {
        var result = Select([
            Nic("vEthernet (Default Switch)", "Hyper-V Virtual Ethernet Adapter", "172.20.48.1"),
            Nic("vEthernet (WSL (Hyper-V firewall))", "Hyper-V Virtual Ethernet Adapter #2", "172.30.0.1"),
            Nic("VMware Network Adapter VMnet8", "VMware Virtual Ethernet Adapter", "192.168.56.1"),
            Nic("Loopback Pseudo-Interface 1", "Software Loopback Interface 1", "127.0.0.1", NetworkInterfaceType.Loopback),
            Nic("乙太網路 2", "USB Ethernet", "169.254.10.20"),
            Nic("乙太網路", "Realtek PCIe GbE Family Controller", "fe80::1"),
            Nic("區域連線 2", "WireGuard Tunnel #2", "10.9.0.2", NetworkInterfaceType.Unknown, OperationalStatus.Down),
            Nic("乙太網路", "Realtek PCIe GbE Family Controller", "192.168.1.20"),
        ]);

        var only = Assert.Single(result);
        Assert.Equal(IPAddress.Parse("192.168.1.20"), only.Address);
    }

    [Fact]
    public void Current_returns_only_ipv4_addresses_of_this_computer()
    {
        foreach (var a in LocalAddresses.Current())
        {
            Assert.Equal(System.Net.Sockets.AddressFamily.InterNetwork, a.Address.AddressFamily);
            Assert.False(IPAddress.IsLoopback(a.Address));
        }
    }
}
