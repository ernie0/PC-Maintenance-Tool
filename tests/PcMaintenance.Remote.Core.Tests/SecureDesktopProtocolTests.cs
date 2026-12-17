using System.Net;
using PcMaintenance.Remote.Core.Crypto;
using PcMaintenance.Remote.Core.Protocol;

namespace PcMaintenance.Remote.Core.Tests;

/// <summary>安全桌面簽章與網路喚醒的格式。</summary>
public class SecureDesktopProtocolTests
{
    [Fact]
    public void A_signed_proof_survives_the_wire_and_is_tied_to_the_address_the_controller_reached()
    {
        using var id = ControllerIdentity.Create();
        byte[] nonce = Enumerable.Range(1, SecureDesktopProtocol.NonceLength).Select(i => (byte)i).ToArray();
        byte[] proof = SecureDesktopProtocol.EncodeProof(nonce, id.PublicKey, "192.0.2.10", id.SignSecureDesktop(nonce, "192.0.2.10"));

        Assert.True(SecureDesktopProtocol.TryDecodeProof(proof, out var n, out var key, out string target, out var sig));
        Assert.Equal(nonce, n);
        Assert.Equal("192.0.2.10", target);
        Assert.True(SessionBinding.VerifySecureDesktop(key, n, target, sig));
        // 轉送到別台：簽的是別的位址，換了位址就驗不過
        Assert.False(SessionBinding.VerifySecureDesktop(key, n, "192.0.2.11", sig));
    }

    [Fact]
    public void A_connection_signature_cannot_be_reused_to_unlock_the_secure_desktop()
    {
        using var id = ControllerIdentity.Create();
        byte[] value = new byte[SecureDesktopProtocol.NonceLength];
        Assert.False(SessionBinding.VerifySecureDesktop(id.PublicKey, value, "192.0.2.10", id.SignChannel(value)));
        Assert.False(SessionBinding.VerifyChannel(id.PublicKey, value, id.SignSecureDesktop(value, "192.0.2.10")));
    }

    [Fact]
    public void The_magic_packet_is_six_FF_bytes_then_the_address_sixteen_times()
    {
        byte[] packet = WakeOnLan.BuildMagicPacket("00-11-22-AA-bb-cc");
        Assert.Equal(102, packet.Length);
        Assert.All(packet[..6], b => Assert.Equal(0xFF, b));
        for (int i = 0; i < 16; i++)
            Assert.Equal(new byte[] { 0x00, 0x11, 0x22, 0xAA, 0xBB, 0xCC }, packet[(6 + i * 6)..(12 + i * 6)]);

        Assert.False(WakeOnLan.IsValidMac("00:00:00:00:00:00"));
        Assert.False(WakeOnLan.IsValidMac("0011223344"));
        Assert.Equal(IPAddress.Parse("192.168.10.255"),
            WakeOnLan.DirectedBroadcast(IPAddress.Parse("192.168.10.37"), IPAddress.Parse("255.255.255.0")));
    }

    [Fact]
    public void A_computer_on_another_subnet_also_gets_the_packet_at_its_own_address_and_subnet()
    {
        var locals = new[] { (IPAddress.Parse("192.0.2.20"), IPAddress.Parse("255.255.255.0")) };

        Assert.Equal([IPAddress.Parse("198.51.100.37"), IPAddress.Parse("198.51.100.255")],
            WakeOnLan.RemoteTargets(IPAddress.Parse("198.51.100.37"), locals));
        Assert.Empty(WakeOnLan.RemoteTargets(IPAddress.Parse("192.0.2.37"), locals));
        Assert.Empty(WakeOnLan.RemoteTargets(IPAddress.Loopback, locals));
        Assert.Empty(WakeOnLan.RemoteTargets(IPAddress.Parse("198.51.100.255"), locals));
    }

    [Fact]
    public void Agent_info_keeps_only_valid_network_card_addresses()
    {
        byte[] payload = AgentInfoProtocol.Encode(new AgentInfo("123456789", "示範電腦", ["001122AABBCC", "不是位址", "000000000000"]));
        Assert.True(AgentInfoProtocol.TryDecode(payload, out var info));
        Assert.Equal("123456789", info.Code);
        Assert.Equal(["001122AABBCC"], info.MacAddresses);
    }
}
