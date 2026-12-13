using System.Security.Cryptography;
using PcMaintenance.Remote.Agent.Session;
using PcMaintenance.Remote.Core.Crypto;
using PcMaintenance.Remote.Core.Protocol;

namespace PcMaintenance.Remote.Agent.Tests;

public sealed class UnattendedStoreTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), "pcm-unattended-" + Guid.NewGuid().ToString("N") + ".json");

    private string AuditPath => Path.Combine(Path.GetDirectoryName(_path)!,
        Path.GetFileNameWithoutExtension(_path) + "-access.log");

    public void Dispose()
    {
        try { File.Delete(_path); } catch { }
        try { File.Delete(_path + ".tmp"); } catch { }
        try { File.Delete(AuditPath); } catch { }
    }

    private UnattendedStore NewStore() => new(_path);

    private static readonly byte[] Binding = RandomNumberGenerator.GetBytes(32);

    private static DirectAuthRequest Request(ControllerIdentity id, string name, string? password, byte[]? binding = null) =>
        new()
        {
            AdminName = name,
            UnattendedPassword = password,
            ControllerPublicKey = id.PublicKey,
            ControllerSignature = id.SignChannel(binding ?? Binding),
        };

    [Fact]
    public void A_fresh_store_is_not_ready_and_rejects_everything()
    {
        var store = NewStore();
        using var id = ControllerIdentity.Create();
        Assert.False(store.Ready);
        Assert.Equal(UnattendedResult.Disabled, store.Evaluate(Request(id, "甲", "pw"), Binding).Result);
    }

    [Fact]
    public void Enabling_needs_a_password_to_become_ready()
    {
        var store = NewStore();
        store.SetEnabled(true);
        Assert.False(store.Ready); // 還沒設密碼
        store.SetPassword("工地-A1");
        Assert.True(store.Ready);
    }

    [Fact]
    public void Correct_password_but_unpaired_and_closed_is_not_paired()
    {
        var store = NewStore();
        store.SetEnabled(true);
        store.SetPassword("工地-A1");
        using var id = ControllerIdentity.Create();

        Assert.Equal(UnattendedResult.NotPaired, store.Evaluate(Request(id, "甲", "工地-A1"), Binding).Result);
    }

    [Fact]
    public void Open_pairing_accepts_and_records_the_controller_then_works_after_closing()
    {
        var store = NewStore();
        store.SetEnabled(true);
        store.SetPassword("工地-A1");
        store.SetAllowNewPairing(true);
        store.SetComputerKind(ComputerKind.Employee);
        using var id = ControllerIdentity.Create();

        var first = store.Evaluate(Request(id, "資訊人員甲", "工地-A1"), Binding);
        Assert.Equal(UnattendedResult.Accepted, first.Result);
        Assert.True(first.NewlyPaired);
        Assert.True(first.ShowIndicator); // 員工電腦顯示提示
        Assert.Equal("資訊人員甲", first.Label);
        var paired = Assert.Single(store.Current.Paired);
        Assert.Equal(id.Fingerprint, paired.Fingerprint);

        // 關閉配對後，同一台已配對的控制端還是連得上
        store.SetAllowNewPairing(false);
        var again = store.Evaluate(Request(id, "資訊人員甲", "工地-A1"), Binding);
        Assert.Equal(UnattendedResult.Accepted, again.Result);
        Assert.False(again.NewlyPaired);
        Assert.Single(store.Current.Paired); // 沒有重複登錄
    }

    [Fact]
    public void Unmanned_computer_does_not_show_an_indicator()
    {
        var store = NewStore();
        store.SetEnabled(true);
        store.SetPassword("工地-A1");
        store.SetAllowNewPairing(true);
        store.SetComputerKind(ComputerKind.Unmanned);
        using var id = ControllerIdentity.Create();

        Assert.False(store.Evaluate(Request(id, "甲", "工地-A1"), Binding).ShowIndicator);
    }

    [Fact]
    public void Wrong_password_is_reported_as_wrong_password()
    {
        var store = NewStore();
        store.SetEnabled(true);
        store.SetPassword("工地-A1");
        store.SetAllowNewPairing(true);
        using var id = ControllerIdentity.Create();

        Assert.Equal(UnattendedResult.WrongPassword, store.Evaluate(Request(id, "甲", "錯的"), Binding).Result);
        Assert.Empty(store.Current.Paired); // 密碼錯不會配對
    }

    [Fact]
    public void A_signature_that_does_not_match_the_connection_is_rejected()
    {
        var store = NewStore();
        store.SetEnabled(true);
        store.SetPassword("工地-A1");
        store.SetAllowNewPairing(true);
        using var id = ControllerIdentity.Create();

        // 簽的是別條連線的綁定值，對不上這次的 Binding
        var req = Request(id, "甲", "工地-A1", binding: RandomNumberGenerator.GetBytes(32));
        Assert.Equal(UnattendedResult.SignatureInvalid, store.Evaluate(req, Binding).Result);
    }

    [Fact]
    public void A_missing_public_key_or_signature_is_rejected()
    {
        var store = NewStore();
        store.SetEnabled(true);
        store.SetPassword("工地-A1");

        var req = new DirectAuthRequest { AdminName = "甲", UnattendedPassword = "工地-A1" };
        Assert.Equal(UnattendedResult.SignatureInvalid, store.Evaluate(req, Binding).Result);
    }

    [Fact]
    public void Removing_a_paired_controller_blocks_it_again()
    {
        var store = NewStore();
        store.SetEnabled(true);
        store.SetPassword("工地-A1");
        store.SetAllowNewPairing(true);
        using var id = ControllerIdentity.Create();
        store.Evaluate(Request(id, "甲", "工地-A1"), Binding);
        store.SetAllowNewPairing(false);

        store.RemovePaired(id.Fingerprint);

        Assert.Empty(store.Current.Paired);
        Assert.Equal(UnattendedResult.NotPaired, store.Evaluate(Request(id, "甲", "工地-A1"), Binding).Result);
    }

    [Fact]
    public void Settings_and_pairings_survive_a_reload()
    {
        var store = NewStore();
        store.SetEnabled(true);
        store.SetPassword("工地-A1");
        store.SetComputerKind(ComputerKind.Unmanned);
        store.SetAllowNewPairing(true);
        using var id = ControllerIdentity.Create();
        store.Evaluate(Request(id, "資訊人員甲", "工地-A1"), Binding);

        var reloaded = NewStore();
        Assert.True(reloaded.Ready);
        Assert.Equal(ComputerKind.Unmanned, reloaded.Current.ComputerKind);
        Assert.True(reloaded.Current.AllowNewPairing);
        var paired = Assert.Single(reloaded.Current.Paired);
        Assert.Equal(id.Fingerprint, paired.Fingerprint);
        Assert.Equal("資訊人員甲", paired.Label);
        // 重新載入後密碼仍驗得過（存的是雜湊）
        Assert.Equal(UnattendedResult.Accepted, reloaded.Evaluate(Request(id, "資訊人員甲", "工地-A1"), Binding).Result);
    }

    [Fact]
    public void Clearing_the_password_turns_it_off()
    {
        var store = NewStore();
        store.SetEnabled(true);
        store.SetPassword("工地-A1");
        Assert.True(store.Ready);
        store.SetPassword("");
        Assert.False(store.Ready);
    }

    [Fact]
    public void Accepted_connection_is_recorded_for_accountability()
    {
        var store = NewStore();
        store.SetEnabled(true);
        store.SetPassword("工地-A1");
        store.SetAllowNewPairing(true);
        using var id = ControllerIdentity.Create();
        store.Evaluate(Request(id, "資訊人員甲", "工地-A1"), Binding);

        var entry = Assert.Single(store.RecentConnections(10));
        Assert.Equal(nameof(UnattendedResult.Accepted), entry.Result);
        Assert.True(entry.NewlyPaired);
        Assert.Equal("資訊人員甲", entry.Label);
        Assert.Equal(id.Fingerprint, entry.Fingerprint);
    }

    [Fact]
    public void Wrong_password_attempt_is_recorded_with_who_tried()
    {
        var store = NewStore();
        store.SetEnabled(true);
        store.SetPassword("工地-A1");
        store.SetAllowNewPairing(true);
        using var id = ControllerIdentity.Create();
        store.Evaluate(Request(id, "資訊人員甲", "錯的"), Binding);

        var entry = Assert.Single(store.RecentConnections(10));
        Assert.Equal(nameof(UnattendedResult.WrongPassword), entry.Result);
        Assert.False(entry.NewlyPaired);
        // 簽章驗過才算密碼，所以記得到是誰在試
        Assert.Equal("資訊人員甲", entry.Label);
        Assert.Equal(id.Fingerprint, entry.Fingerprint);
    }

    [Fact]
    public void Recent_connections_are_newest_first_and_bounded()
    {
        var store = NewStore();
        store.SetEnabled(true);
        store.SetPassword("工地-A1");
        store.SetAllowNewPairing(true);
        using var id = ControllerIdentity.Create();

        store.Evaluate(Request(id, "甲", "錯的"), Binding);      // WrongPassword
        store.Evaluate(Request(id, "甲", "工地-A1"), Binding);   // Accepted（首次配對）
        store.Evaluate(Request(id, "甲", "工地-A1"), Binding);   // Accepted（已配對）

        var recent = store.RecentConnections(2);
        Assert.Equal(2, recent.Count);                          // 受 max 限制
        Assert.All(recent, e => Assert.Equal(nameof(UnattendedResult.Accepted), e.Result)); // 最新兩筆
    }

    [Fact]
    public void Disabled_attempts_are_not_recorded()
    {
        var store = NewStore(); // 沒開無人值守
        using var id = ControllerIdentity.Create();
        store.Evaluate(Request(id, "甲", "pw"), Binding);

        Assert.Empty(store.RecentConnections(10));
        Assert.False(File.Exists(AuditPath)); // 連檔都不該建
    }

    [Fact]
    public void Audit_entries_survive_a_reload()
    {
        var store = NewStore();
        store.SetEnabled(true);
        store.SetPassword("工地-A1");
        store.SetAllowNewPairing(true);
        using var id = ControllerIdentity.Create();
        store.Evaluate(Request(id, "資訊人員甲", "工地-A1"), Binding);

        var reloaded = NewStore();
        var entry = Assert.Single(reloaded.RecentConnections(10));
        Assert.Equal(nameof(UnattendedResult.Accepted), entry.Result);
        Assert.Equal("資訊人員甲", entry.Label);
    }
}
