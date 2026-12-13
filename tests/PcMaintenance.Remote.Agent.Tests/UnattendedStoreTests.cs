using System.Security.Cryptography;
using PcMaintenance.Remote.Agent.Session;
using PcMaintenance.Remote.Core.Crypto;
using PcMaintenance.Remote.Core.Protocol;

namespace PcMaintenance.Remote.Agent.Tests;

public sealed class UnattendedStoreTests : IDisposable
{
    private const string Pw = "工地-A1-密碼";

    private readonly UnattendedTestFolder _folder = new();
    private readonly TestClock _clock = new();

    public void Dispose() => _folder.Dispose();

    private UnattendedStore NewStore(IUnattendedProtection? protection = null) =>
        new(_folder.ConfigPath, _clock, protection: protection);

    /// <summary>開好無人值守、設好密碼的設定（還沒有配對任何電腦）。</summary>
    private UnattendedStore ReadyStore(bool openPairing = false)
    {
        var store = NewStore();
        store.SetEnabled(true);
        store.SetPassword(Pw);
        if (openPairing) store.OpenPairing();
        return store;
    }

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
        store.SetPassword(Pw);
        Assert.True(store.Ready);
    }

    [Theory]
    [InlineData("a1-b2")]        // 太短
    [InlineData("abcdefghij")]   // 只有一種字
    [InlineData("1234567890")]   // 只有一種字
    [InlineData("aaaaaaaa1")]    // 重複太多
    public void A_weak_fixed_password_is_refused(string weak)
    {
        var store = NewStore();
        store.SetEnabled(true);

        var error = Assert.Throws<ArgumentException>(() => store.SetPassword(weak));
        Assert.False(string.IsNullOrWhiteSpace(error.Message)); // 訊息要能直接給人看
        Assert.False(store.Ready);                              // 沒有被設進去
    }

    [Fact]
    public void An_unpaired_controller_is_turned_away_without_its_password_being_checked()
    {
        var store = ReadyStore(); // 沒開放配對
        using var id = ControllerIdentity.Create();

        // 密碼對不對都一樣回「未配對」：陌生的電腦沒辦法拿這裡試密碼。
        Assert.Equal(UnattendedResult.NotPaired, store.Evaluate(Request(id, "甲", Pw), Binding).Result);
        Assert.Equal(UnattendedResult.NotPaired, store.Evaluate(Request(id, "甲", "錯的"), Binding).Result);
    }

    [Fact]
    public void Open_pairing_accepts_and_records_the_controller_then_works_after_closing()
    {
        var store = ReadyStore(openPairing: true);
        store.SetComputerKind(ComputerKind.Employee);
        using var id = ControllerIdentity.Create();

        var first = store.Evaluate(Request(id, "資訊人員甲", Pw), Binding);
        Assert.Equal(UnattendedResult.Accepted, first.Result);
        Assert.True(first.NewlyPaired);
        Assert.True(first.ShowIndicator); // 員工電腦顯示提示
        Assert.Equal("資訊人員甲", first.Label);
        var paired = Assert.Single(store.Current.Paired);
        Assert.Equal(id.Fingerprint, paired.Fingerprint);

        // 關閉配對後，同一台已配對的控制端還是連得上
        store.ClosePairing();
        var again = store.Evaluate(Request(id, "資訊人員甲", Pw), Binding);
        Assert.Equal(UnattendedResult.Accepted, again.Result);
        Assert.False(again.NewlyPaired);
        Assert.Single(store.Current.Paired); // 沒有重複登錄
    }

    [Fact]
    public void Pairing_closes_by_itself_when_the_time_is_up()
    {
        var store = ReadyStore(openPairing: true);
        using var late = ControllerIdentity.Create();

        _clock.Now += UnattendedStore.PairingWindow - TimeSpan.FromMinutes(1);
        Assert.True(store.IsPairingOpen);

        _clock.Now += TimeSpan.FromMinutes(2); // 超過時限，沒有人去關
        Assert.False(store.IsPairingOpen);
        Assert.Equal(UnattendedResult.NotPaired, store.Evaluate(Request(late, "晚到的電腦", Pw), Binding).Result);
        Assert.Empty(store.Current.Paired);
    }

    [Fact]
    public void Unmanned_computer_does_not_show_an_indicator()
    {
        var store = ReadyStore(openPairing: true);
        store.SetComputerKind(ComputerKind.Unmanned);
        using var id = ControllerIdentity.Create();

        Assert.False(store.Evaluate(Request(id, "甲", Pw), Binding).ShowIndicator);
    }

    [Fact]
    public void Wrong_password_is_reported_as_wrong_password()
    {
        var store = ReadyStore(openPairing: true);
        using var newcomer = ControllerIdentity.Create();
        using var paired = ControllerIdentity.Create();
        store.Evaluate(Request(paired, "已配對", Pw), Binding);
        store.ClosePairing();
        store.OpenPairing();

        // 開放配對期間的新電腦：密碼錯不會配對
        Assert.Equal(UnattendedResult.WrongPassword, store.Evaluate(Request(newcomer, "甲", "錯的"), Binding).Result);
        Assert.Single(store.Current.Paired);

        // 已配對的電腦密碼錯也是擋下
        store.ClosePairing();
        Assert.Equal(UnattendedResult.WrongPassword, store.Evaluate(Request(paired, "已配對", "錯的"), Binding).Result);
    }

    [Fact]
    public void A_signature_that_does_not_match_the_connection_is_rejected()
    {
        var store = ReadyStore(openPairing: true);
        using var id = ControllerIdentity.Create();

        // 簽的是別條連線的綁定值，對不上這次的 Binding
        var req = Request(id, "甲", Pw, binding: RandomNumberGenerator.GetBytes(32));
        Assert.Equal(UnattendedResult.SignatureInvalid, store.Evaluate(req, Binding).Result);
    }

    [Fact]
    public void A_missing_public_key_or_signature_is_rejected()
    {
        var store = ReadyStore();

        var req = new DirectAuthRequest { AdminName = "甲", UnattendedPassword = Pw };
        Assert.Equal(UnattendedResult.SignatureInvalid, store.Evaluate(req, Binding).Result);
    }

    [Fact]
    public void Removing_a_paired_controller_blocks_it_again()
    {
        var store = ReadyStore(openPairing: true);
        using var id = ControllerIdentity.Create();
        store.Evaluate(Request(id, "甲", Pw), Binding);
        store.ClosePairing();

        store.RemovePaired(id.Fingerprint);

        Assert.Empty(store.Current.Paired);
        Assert.Equal(UnattendedResult.NotPaired, store.Evaluate(Request(id, "甲", Pw), Binding).Result);
    }

    [Fact]
    public void Settings_and_pairings_survive_a_reload()
    {
        var store = ReadyStore(openPairing: true);
        store.SetComputerKind(ComputerKind.Unmanned);
        using var id = ControllerIdentity.Create();
        store.Evaluate(Request(id, "資訊人員甲", Pw), Binding);

        var reloaded = NewStore();
        Assert.True(reloaded.Ready);
        Assert.Equal(ComputerKind.Unmanned, reloaded.Current.ComputerKind);
        Assert.True(reloaded.IsPairingOpen);
        var paired = Assert.Single(reloaded.Current.Paired);
        Assert.Equal(id.Fingerprint, paired.Fingerprint);
        Assert.Equal("資訊人員甲", paired.Label);
        // 重新載入後密碼仍驗得過（存的是雜湊）
        Assert.Equal(UnattendedResult.Accepted, reloaded.Evaluate(Request(id, "資訊人員甲", Pw), Binding).Result);
    }

    [Fact]
    public void Clearing_the_password_turns_it_off()
    {
        var store = ReadyStore();
        Assert.True(store.Ready);
        store.SetPassword("");
        Assert.False(store.Ready);
    }

    [Fact]
    public void A_paired_connection_does_not_rewrite_the_settings_file()
    {
        var store = ReadyStore(openPairing: true);
        using var id = ControllerIdentity.Create();
        store.Evaluate(Request(id, "甲", Pw), Binding); // 配對（這次會寫）
        store.ClosePairing();
        DateTime before = File.GetLastWriteTimeUtc(_folder.ConfigPath);
        byte[] content = File.ReadAllBytes(_folder.ConfigPath);

        Assert.Equal(UnattendedResult.Accepted, store.Evaluate(Request(id, "甲", Pw), Binding).Result);

        Assert.Equal(before, File.GetLastWriteTimeUtc(_folder.ConfigPath));
        Assert.Equal(content, File.ReadAllBytes(_folder.ConfigPath));
    }

    [Fact]
    public void Changes_made_by_another_process_are_picked_up_without_restarting()
    {
        var agent = NewStore();      // 被控端開著
        int changed = 0;
        agent.Changed += () => changed++;
        Assert.False(agent.Ready);

        var settings = NewStore();   // 另一個程序（例如系統管理員開的設定視窗）
        settings.SetEnabled(true);
        settings.SetPassword(Pw);

        Assert.True(agent.Ready);
        Assert.True(changed > 0);
    }

    // ---- 鎖定（系統管理員管理）後，被控端以一般身分面對的情形 ----

    [NonElevatedFact]
    public void A_locked_folder_still_lets_paired_controllers_in_and_keeps_the_record()
    {
        using var id = ControllerIdentity.Create();
        var setup = ReadyStore(openPairing: true);
        setup.Evaluate(Request(id, "資訊人員甲", Pw), Binding);
        setup.ClosePairing();
        byte[] content = File.ReadAllBytes(_folder.ConfigPath);
        _folder.Lock();

        var agent = NewStore();
        Assert.Equal(UnattendedAccess.ReadOnly, agent.Access);
        Assert.True(agent.Ready);

        // 已配對的電腦照常連入，而且這次連線有寫進紀錄
        int recorded = agent.RecentConnections(50).Count;
        Assert.Equal(UnattendedResult.Accepted, agent.Evaluate(Request(id, "資訊人員甲", Pw), Binding).Result);
        Assert.Equal(recorded + 1, agent.RecentConnections(50).Count);

        // 設定改不動
        Assert.Throws<UnauthorizedAccessException>(() => agent.SetEnabled(false));
        Assert.Throws<UnauthorizedAccessException>(() => agent.SetPassword("另一組-密碼-2"));
        Assert.Throws<UnauthorizedAccessException>(() => agent.OpenPairing());
        Assert.Equal(content, File.ReadAllBytes(_folder.ConfigPath));
        Assert.Empty(Directory.GetFiles(_folder.Directory, "*.tmp")); // 沒留下寫到一半的暫存檔
    }

    [NonElevatedFact]
    public void In_a_locked_folder_a_new_controller_leaves_a_request_for_an_administrator_to_approve()
    {
        using var newcomer = ControllerIdentity.Create();
        ReadyStore(openPairing: true);
        _folder.Lock();

        var agent = NewStore();
        // 開放配對期間、密碼正確，但被控端寫不進配對清單：留下要求，不直接放行
        var first = agent.Evaluate(Request(newcomer, "資訊人員乙", Pw), Binding);
        Assert.Equal(UnattendedResult.PairingRequested, first.Result);
        Assert.Empty(agent.Current.Paired);
        agent.Evaluate(Request(newcomer, "資訊人員乙", Pw), Binding); // 再試一次也只算一筆要求

        var pending = Assert.Single(agent.PendingPairings());
        Assert.Equal(newcomer.Fingerprint, pending.Fingerprint);
        Assert.Equal("資訊人員乙", pending.Label);
        Assert.Throws<UnauthorizedAccessException>(() => agent.ApprovePairing(newcomer.Fingerprint)); // 被控端自己核准不了
        Assert.Throws<UnauthorizedAccessException>(() => agent.DismissPairing(newcomer.Fingerprint)); // 也不能自己把要求拿掉
        Assert.Single(agent.PendingPairings());

        // 系統管理員（寫得動的人）核准
        _folder.Unlock();
        NewStore().ApprovePairing(newcomer.Fingerprint);
        _folder.Lock();

        // 開著的被控端不用重開就認得新的配對
        Assert.Equal(UnattendedResult.Accepted, agent.Evaluate(Request(newcomer, "資訊人員乙", Pw), Binding).Result);
        Assert.Empty(agent.PendingPairings());
        Assert.Equal("資訊人員乙", Assert.Single(agent.Current.Paired).Label);
    }

    [NonElevatedFact]
    public void In_a_locked_folder_a_wrong_password_does_not_leave_a_pairing_request()
    {
        using var stranger = ControllerIdentity.Create();
        ReadyStore(openPairing: true);
        _folder.Lock();

        var agent = NewStore();
        Assert.Equal(UnattendedResult.WrongPassword, agent.Evaluate(Request(stranger, "陌生電腦", "錯的"), Binding).Result);
        Assert.Empty(agent.PendingPairings());
    }

    [Fact]
    public void A_pairing_request_expires()
    {
        using var newcomer = ControllerIdentity.Create();
        var audit = new UnattendedAudit(_folder.AuditPath, _clock);
        audit.Record(new UnattendedAuditEntry
        {
            Utc = _clock.Now,
            Result = nameof(UnattendedResult.PairingRequested),
            Label = "資訊人員乙",
            Fingerprint = newcomer.Fingerprint,
        });
        var store = ReadyStore();
        Assert.Single(store.PendingPairings());

        _clock.Now += UnattendedStore.PairingRequestLifetime + TimeSpan.FromMinutes(1);

        Assert.Empty(store.PendingPairings());
        Assert.Throws<InvalidOperationException>(() => store.ApprovePairing(newcomer.Fingerprint));
    }

    [Fact]
    public void Only_a_recorded_request_can_be_approved()
    {
        var store = ReadyStore();
        using var never = ControllerIdentity.Create();

        Assert.Throws<InvalidOperationException>(() => store.ApprovePairing(never.Fingerprint));
        Assert.Empty(store.Current.Paired);
    }

    [Fact]
    public void An_ignored_request_leaves_the_list_until_that_computer_asks_again()
    {
        using var newcomer = ControllerIdentity.Create();
        var audit = new UnattendedAudit(_folder.AuditPath, _clock);
        void Ask() => audit.Record(new UnattendedAuditEntry
        {
            Utc = _clock.Now,
            Result = nameof(UnattendedResult.PairingRequested),
            Label = "不認得的電腦",
            Fingerprint = newcomer.Fingerprint,
        });
        Ask();
        var store = ReadyStore();
        Assert.Single(store.PendingPairings());

        store.DismissPairing(newcomer.Fingerprint);

        Assert.Empty(store.PendingPairings());
        Assert.Throws<InvalidOperationException>(() => store.ApprovePairing(newcomer.Fingerprint)); // 忽略後不能再核准那筆舊要求
        Assert.Contains(store.RecentConnections(5), e => e.Result == UnattendedAudit.PairingDismissed); // 留下紀錄

        _clock.Now += TimeSpan.FromMinutes(1);
        Ask(); // 那台電腦之後又要求一次：重新列出
        Assert.Single(store.PendingPairings());
    }

    [Fact]
    public void A_request_dated_far_in_the_future_is_not_listed()
    {
        // 紀錄檔登入的帳號可以附加內容；寫一筆時間在未來的要求並不能讓它永遠不過期。
        using var newcomer = ControllerIdentity.Create();
        new UnattendedAudit(_folder.AuditPath, _clock).Record(new UnattendedAuditEntry
        {
            Utc = _clock.Now + TimeSpan.FromDays(30),
            Result = nameof(UnattendedResult.PairingRequested),
            Label = "資訊人員乙",
            Fingerprint = newcomer.Fingerprint,
        });

        Assert.Empty(ReadyStore().PendingPairings());
    }

    // ---- 設定檔可不可信 ----

    [Fact]
    public void A_settings_file_planted_by_another_account_is_ignored()
    {
        ReadyStore(openPairing: true); // 檔案內容是「已開啟、開放配對」
        var protection = new FakeProtection { Trust = ConfigTrust.Untrusted, Replaceable = false };
        using var id = ControllerIdentity.Create();
        new UnattendedAudit(_folder.AuditPath, _clock).Record(new UnattendedAuditEntry
        {
            Utc = _clock.Now,
            Result = nameof(UnattendedResult.PairingRequested),
            Label = "一起放進來的配對要求",
            Fingerprint = id.Fingerprint,
        });

        var store = NewStore(protection);

        Assert.Equal(UnattendedAccess.Untrusted, store.Access);
        Assert.False(store.Ready);
        Assert.Empty(store.PendingPairings()); // 同一個資料夾裡的配對要求也不列出
        Assert.Equal(UnattendedResult.Disabled, store.Evaluate(Request(id, "甲", Pw), Binding).Result);
        Assert.Throws<UnauthorizedAccessException>(() => store.SetEnabled(true));
    }

    // ---- 系統管理員接管並鎖定 ----

    [Fact]
    public void An_administrator_must_lock_a_user_made_setup_before_changing_it()
    {
        using var known = ControllerIdentity.Create();
        var user = ReadyStore(openPairing: true);
        user.SetComputerKind(ComputerKind.Unmanned);
        user.Evaluate(Request(known, "資訊人員甲", Pw), Binding);

        var protection = new FakeProtection { IsElevated = true, Lockable = true, Trust = ConfigTrust.CurrentUser };
        var admin = NewStore(protection);
        Assert.Equal(UnattendedAccess.TakeoverRequired, admin.Access);
        Assert.Throws<UnauthorizedAccessException>(() => admin.SetEnabled(false));
        Assert.Equal(0, protection.LockCalls);

        admin.LockForAdministrators("新的-密碼-2026");

        Assert.Equal(1, protection.LockCalls);
        Assert.Equal(UnattendedAccess.Editable, admin.Access);
        Assert.True(admin.Locked);
        // 開關、類型與已配對清單沿用；密碼換成鎖定時輸入的那一組；開放配對一律先關
        Assert.True(admin.Ready);
        Assert.Equal(ComputerKind.Unmanned, admin.Current.ComputerKind);
        Assert.Equal(known.Fingerprint, Assert.Single(admin.Current.Paired).Fingerprint);
        Assert.False(admin.IsPairingOpen);
        Assert.Equal(UnattendedResult.WrongPassword, admin.Evaluate(Request(known, "資訊人員甲", Pw), Binding).Result);
        Assert.Equal(UnattendedResult.Accepted, admin.Evaluate(Request(known, "資訊人員甲", "新的-密碼-2026"), Binding).Result);

        // 鎖定後系統管理員可以照常更改，每次存檔都維持鎖定
        admin.SetComputerKind(ComputerKind.Employee);
        Assert.Equal(2, protection.LockCalls);
    }

    [Fact]
    public void Locking_refuses_a_weak_password_and_needs_administrator_rights()
    {
        ReadyStore();
        var elevated = new FakeProtection { IsElevated = true, Lockable = true };
        Assert.Throws<ArgumentException>(() => NewStore(elevated).LockForAdministrators("123"));
        Assert.Equal(0, elevated.LockCalls);

        var ordinary = new FakeProtection();
        Assert.Throws<UnauthorizedAccessException>(() => NewStore(ordinary).LockForAdministrators("新的-密碼-2026"));
        Assert.Equal(0, ordinary.LockCalls);
    }

    [Fact]
    public void Taking_over_an_untrusted_file_starts_from_scratch()
    {
        using var planted = ControllerIdentity.Create();
        var other = ReadyStore(openPairing: true);
        other.Evaluate(Request(planted, "別人塞的", Pw), Binding);

        var protection = new FakeProtection { IsElevated = true, Lockable = true, Trust = ConfigTrust.Untrusted };
        var admin = NewStore(protection);
        Assert.Equal(UnattendedAccess.TakeoverRequired, admin.Access);

        admin.LockForAdministrators("新的-密碼-2026");

        Assert.Empty(admin.Current.Paired);   // 原本的配對清單不沿用
        Assert.False(admin.Current.Enabled);  // 也不自動開啟，由系統管理員自己決定
    }

    // ---- 當責紀錄 ----

    [Fact]
    public void Accepted_connection_is_recorded_for_accountability()
    {
        var store = ReadyStore(openPairing: true);
        using var id = ControllerIdentity.Create();
        store.Evaluate(Request(id, "資訊人員甲", Pw), Binding);

        var entry = Assert.Single(store.RecentConnections(10));
        Assert.Equal(nameof(UnattendedResult.Accepted), entry.Result);
        Assert.True(entry.NewlyPaired);
        Assert.Equal("資訊人員甲", entry.Label);
        Assert.Equal(id.Fingerprint, entry.Fingerprint);
    }

    [Fact]
    public void Wrong_password_attempt_is_recorded_with_who_tried()
    {
        var store = ReadyStore(openPairing: true);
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
        var store = ReadyStore(openPairing: true);
        using var id = ControllerIdentity.Create();

        store.Evaluate(Request(id, "甲", "錯的"), Binding);   // WrongPassword
        store.Evaluate(Request(id, "甲", Pw), Binding);       // Accepted（首次配對）
        store.Evaluate(Request(id, "甲", Pw), Binding);       // Accepted（已配對）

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
        Assert.False(File.Exists(_folder.AuditPath)); // 連檔都不該建
    }

    [Fact]
    public void Audit_entries_survive_a_reload()
    {
        var store = ReadyStore(openPairing: true);
        using var id = ControllerIdentity.Create();
        store.Evaluate(Request(id, "資訊人員甲", Pw), Binding);

        var reloaded = NewStore();
        var entry = Assert.Single(reloaded.RecentConnections(10));
        Assert.Equal(nameof(UnattendedResult.Accepted), entry.Result);
        Assert.Equal("資訊人員甲", entry.Label);
    }
}
