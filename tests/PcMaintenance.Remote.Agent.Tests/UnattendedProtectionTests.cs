using System.Security.AccessControl;
using System.Security.Principal;
using PcMaintenance.Remote.Agent.Session;

namespace PcMaintenance.Remote.Agent.Tests;

/// <summary>
/// 無人值守設定檔的權限把關：哪些擁有者／權限組合可以採用、鎖定後一般身分實際做得到什麼。
/// </summary>
public sealed class UnattendedProtectionTests : IDisposable
{
    private readonly UnattendedTestFolder _folder = new();

    public void Dispose() => _folder.Dispose();

    // 兩個一般帳號（任意的示範 SID）
    private const string Me = "S-1-5-21-1111111111-2222222222-3333333333-1001";
    private const string Other = "S-1-5-21-1111111111-2222222222-3333333333-1002";

    private static ConfigTrust Classify(string sddl, bool isDirectory, string currentUser = Me) =>
        WindowsUnattendedProtection.Classify(new RawSecurityDescriptor(sddl), new SecurityIdentifier(currentUser), isDirectory);

    [Theory]
    // 鎖定後的資料夾與裡面的設定檔：只有 SYSTEM／Administrators 改得動
    [InlineData("O:BAD:PAI(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OICI;0x1200a9;;;BU)", true, ConfigTrust.Administrators)]
    [InlineData("O:BAD:AI(A;ID;FA;;;SY)(A;ID;FA;;;BA)(A;ID;0x1200a9;;;BU)", false, ConfigTrust.Administrators)]
    // 只給子項目繼承的項目不作用在自己身上，不算
    [InlineData("O:BAD:PAI(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OICIIO;GA;;;BU)(A;;0x1200a9;;;BU)", true, ConfigTrust.Administrators)]
    // 目前帳號自己在 ProgramData 底下建的資料夾與檔案（Users 可以在資料夾裡新增檔案，但動不了既有的檔案）
    [InlineData("O:" + Me + "D:AI(A;OICIID;FA;;;SY)(A;OICIID;FA;;;BA)(A;ID;FA;;;" + Me + ")(A;OICIIOID;GA;;;CO)(A;OICIID;0x1200a9;;;BU)(A;CIID;DCLCRPCR;;;BU)", true, ConfigTrust.CurrentUser)]
    [InlineData("O:" + Me + "D:AI(A;ID;FA;;;SY)(A;ID;FA;;;BA)(A;ID;FA;;;" + Me + ")(A;ID;0x1200a9;;;BU)", false, ConfigTrust.CurrentUser)]
    // 系統管理員的檔案，但另外開放目前帳號修改：採用，但不算鎖定
    [InlineData("O:BAD:(A;;FA;;;SY)(A;;FA;;;BA)(A;;0x1301bf;;;" + Me + ")", false, ConfigTrust.CurrentUser)]
    // 別的一般帳號建立的
    [InlineData("O:" + Other + "D:AI(A;ID;FA;;;SY)(A;ID;FA;;;BA)(A;ID;FA;;;" + Other + ")(A;ID;0x1200a9;;;BU)", false, ConfigTrust.Untrusted)]
    [InlineData("O:" + Other + "D:PAI(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OICI;0x1200a9;;;BU)", true, ConfigTrust.Untrusted)]
    // 系統管理員的檔案，但別的帳號或群組改得動
    [InlineData("O:BAD:(A;;FA;;;SY)(A;;FA;;;BA)(A;;0x1301bf;;;BU)", false, ConfigTrust.Untrusted)]
    [InlineData("O:BAD:(A;;FA;;;SY)(A;;FA;;;BA)(A;;FA;;;WD)", false, ConfigTrust.Untrusted)]
    [InlineData("O:BAD:(A;;FA;;;SY)(A;;FA;;;BA)(A;;0x1301bf;;;" + Other + ")", false, ConfigTrust.Untrusted)]
    [InlineData("O:BAD:(A;;FA;;;SY)(A;;FA;;;BA)(A;;0x100004;;;BU)", false, ConfigTrust.Untrusted)] // 連「只能附加」都不行
    // 資料夾：別人刪得掉、換得掉裡面的檔案
    [InlineData("O:BAD:(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OICI;0x1200a9;;;BU)(A;;0x40;;;BU)", true, ConfigTrust.Untrusted)]
    [InlineData("O:BAD:(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OICI;0x1301bf;;;BU)", true, ConfigTrust.Untrusted)]
    // 沒有 DACL＝任何人完全控制
    [InlineData("O:BA", false, ConfigTrust.Untrusted)]
    public void Who_may_change_the_file_decides_whether_it_is_used(string sddl, bool isDirectory, ConfigTrust expected)
    {
        Assert.Equal(expected, Classify(sddl, isDirectory));
    }

    [Fact]
    public void Another_accounts_folder_is_not_trusted_even_when_this_account_could_read_it()
    {
        // 同一份「帳號甲自己建的」權限，從帳號乙來看就是別人建的。
        const string mine = "O:" + Me + "D:AI(A;ID;FA;;;SY)(A;ID;FA;;;BA)(A;ID;FA;;;" + Me + ")(A;ID;0x1200a9;;;BU)";
        Assert.Equal(ConfigTrust.CurrentUser, Classify(mine, isDirectory: false, currentUser: Me));
        Assert.Equal(ConfigTrust.Untrusted, Classify(mine, isDirectory: false, currentUser: Other));
    }

    [Fact]
    public void A_file_this_account_just_made_is_used_for_this_account()
    {
        File.WriteAllText(_folder.ConfigPath, "{}");
        var protection = new WindowsUnattendedProtection();

        Assert.Equal(ConfigTrust.CurrentUser, protection.Classify(_folder.ConfigPath));
        Assert.True(protection.CanReplace(_folder.ConfigPath));
    }

    [Fact]
    public void A_windows_system_file_counts_as_administrator_only()
    {
        // 真實的系統檔：擁有者是 TrustedInstaller／Administrators，一般帳號只能讀。
        string systemFile = Path.Combine(Environment.SystemDirectory, "kernel32.dll");
        Assert.Equal(ConfigTrust.Administrators, new WindowsUnattendedProtection().Classify(systemFile));
    }

    [Fact]
    public void A_missing_file_is_not_trusted()
    {
        Assert.Equal(ConfigTrust.Untrusted, new WindowsUnattendedProtection().Classify(_folder.ConfigPath));
    }

    [Fact]
    public void Only_the_fixed_settings_folder_is_ever_locked()
    {
        // 就算已提權，也只鎖指定的設定資料夾；別的位置（測試、覆寫路徑）不去動它的權限。
        var protection = new WindowsUnattendedProtection(managedDirectory: _folder.Directory);
        string elsewhere = Path.Combine(Path.GetTempPath(), "somewhere-else", "unattended.json");

        Assert.False(protection.CanLock(elsewhere));
        Assert.Equal(protection.IsElevated, protection.CanLock(_folder.ConfigPath));
        Assert.Throws<UnauthorizedAccessException>(() => protection.Lock(elsewhere, elsewhere + ".log"));
    }

    [NonElevatedFact]
    public void After_locking_an_ordinary_account_can_read_but_not_replace_the_settings()
    {
        File.WriteAllText(_folder.ConfigPath, "{\"Enabled\":true}");
        var protection = new WindowsUnattendedProtection();
        Assert.True(protection.CanReplace(_folder.ConfigPath));

        _folder.Lock();

        Assert.False(protection.CanReplace(_folder.ConfigPath));
        Assert.Equal("{\"Enabled\":true}", File.ReadAllText(_folder.ConfigPath)); // 讀得到
        Assert.Throws<UnauthorizedAccessException>(() => File.WriteAllText(_folder.ConfigPath, "{}"));
        Assert.Throws<UnauthorizedAccessException>(() => File.Delete(_folder.ConfigPath));
        Assert.Throws<UnauthorizedAccessException>(() => File.WriteAllText(Path.Combine(_folder.Directory, "new.json"), "{}"));
        // 沒有因為試寫而留下任何檔案
        Assert.Equal(2, Directory.GetFiles(_folder.Directory).Length);
    }

    [NonElevatedFact]
    public void After_locking_the_record_can_only_be_appended_to()
    {
        var audit = new UnattendedAudit(_folder.AuditPath);
        audit.Record(new UnattendedAuditEntry { Utc = DateTimeOffset.UtcNow, Result = nameof(UnattendedResult.Accepted), Label = "鎖定前" });
        _folder.Lock();

        audit.Record(new UnattendedAuditEntry { Utc = DateTimeOffset.UtcNow, Result = nameof(UnattendedResult.Accepted), Label = "鎖定後" });

        Assert.Equal(new[] { "鎖定後", "鎖定前" }, audit.Recent(10).Select(e => e.Label).ToArray());
        // 既有紀錄改不了、清不掉、刪不掉
        Assert.Throws<UnauthorizedAccessException>(() => File.WriteAllText(_folder.AuditPath, ""));
        Assert.Throws<UnauthorizedAccessException>(() => File.Delete(_folder.AuditPath));
        long size = new FileInfo(_folder.AuditPath).Length;
        audit.TrimIfLarge(threshold: 1); // 整理（要改寫檔案）做不到，但不能出錯、也不能弄壞紀錄
        Assert.Equal(size, new FileInfo(_folder.AuditPath).Length);
    }

    [ElevatedFact]
    public void An_administrator_locking_the_folder_makes_it_administrator_only()
    {
        // 需要提權：真的把擁有者改成 Administrators、關閉繼承。
        var protection = new WindowsUnattendedProtection(managedDirectory: _folder.Directory);
        var store = new UnattendedStore(_folder.ConfigPath, protection: protection);

        store.SetEnabled(true);
        store.SetPassword("工地-A1-密碼");

        Assert.True(store.Locked);
        Assert.Equal(UnattendedAccess.Editable, store.Access);
        Assert.Equal(ConfigTrust.Administrators, protection.Classify(_folder.ConfigPath));

        var directory = new DirectoryInfo(_folder.Directory).GetAccessControl();
        Assert.True(directory.AreAccessRulesProtected); // 不再繼承上層的權限
        var administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        Assert.Equal(administrators, directory.GetOwner(typeof(SecurityIdentifier)));
        // 設定檔與紀錄檔的擁有者也明確是 Administrators（不是剛好提權的那個人的帳號）
        Assert.Equal(administrators, new FileInfo(_folder.ConfigPath).GetAccessControl().GetOwner(typeof(SecurityIdentifier)));
        Assert.Equal(administrators, new FileInfo(_folder.AuditPath).GetAccessControl().GetOwner(typeof(SecurityIdentifier)));

        // 紀錄檔已備妥，Users 多了「只能附加」
        var users = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
        var rules = new FileInfo(_folder.AuditPath).GetAccessControl()
            .GetAccessRules(includeExplicit: true, includeInherited: false, typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>().ToList();
        Assert.Contains(rules, r => r.IdentityReference.Equals(users)
            && r.AccessControlType == AccessControlType.Allow
            && r.FileSystemRights.HasFlag(FileSystemRights.AppendData)
            && !r.FileSystemRights.HasFlag(FileSystemRights.WriteData));

        // 被控端（照常以附加方式）記得進去
        var audit = new UnattendedAudit(_folder.AuditPath);
        audit.Record(new UnattendedAuditEntry { Utc = DateTimeOffset.UtcNow, Result = nameof(UnattendedResult.Accepted), Label = "甲" });
        Assert.Single(audit.Recent(10));
    }

    [ElevatedFact]
    public void The_service_trims_a_full_locked_record_and_keeps_it_append_only()
    {
        // 需要提權：先真的鎖定，再把紀錄檔塞到超過整理門檻（模擬很久沒有系統管理員開設定）。
        var protection = new WindowsUnattendedProtection(managedDirectory: _folder.Directory);
        var store = new UnattendedStore(_folder.ConfigPath, protection: protection);
        store.SetPassword("工地-A1-密碼");
        Assert.True(store.Locked);
        string line = "{\"Utc\":\"2026-12-01T00:00:00+00:00\",\"Result\":\"NotPaired\",\"Label\":\"舊的\"}\n";
        File.AppendAllText(_folder.AuditPath, string.Concat(Enumerable.Repeat(line, 20_000)));
        File.AppendAllText(_folder.AuditPath, "{\"Utc\":\"2026-12-02T00:00:00+00:00\",\"Result\":\"Accepted\",\"Label\":\"最新\"}\n");
        Assert.True(new FileInfo(_folder.AuditPath).Length > 1024 * 1024);

        Assert.True(protection.MaintainLockedAudit(_folder.ConfigPath, _folder.AuditPath));

        Assert.True(new FileInfo(_folder.AuditPath).Length <= UnattendedAudit.TrimKeepBytes);
        Assert.Equal("最新", new UnattendedAudit(_folder.AuditPath).Recent(1).Single().Label);
        var users = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
        var administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var security = new FileInfo(_folder.AuditPath).GetAccessControl();
        Assert.Equal(administrators, security.GetOwner(typeof(SecurityIdentifier)));
        Assert.Contains(security.GetAccessRules(true, false, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>(),
            r => r.IdentityReference.Equals(users) && r.FileSystemRights.HasFlag(FileSystemRights.AppendData)
                && !r.FileSystemRights.HasFlag(FileSystemRights.WriteData));
        Assert.False(protection.MaintainLockedAudit(_folder.ConfigPath, _folder.AuditPath)); // 已經夠小，不再動
    }

    [NonElevatedFact]
    public void Without_administrator_rights_the_record_is_left_alone()
    {
        File.WriteAllText(_folder.ConfigPath, "{}");
        File.WriteAllText(_folder.AuditPath, new string('x', 2 * 1024 * 1024));
        var protection = new WindowsUnattendedProtection(managedDirectory: _folder.Directory);

        Assert.False(protection.MaintainLockedAudit(_folder.ConfigPath, _folder.AuditPath));
        Assert.Equal(2 * 1024 * 1024, new FileInfo(_folder.AuditPath).Length);
    }

    [ElevatedFact]
    public void An_administrator_taking_over_settings_made_without_locking_makes_them_administrator_only()
    {
        // 先用「管不到這個資料夾」的保護建立設定：和登入的帳號自己設定時一樣，存檔不會鎖。
        var unmanaged = new WindowsUnattendedProtection(managedDirectory: Path.Combine(_folder.Directory, "elsewhere"));
        var before = new UnattendedStore(_folder.ConfigPath, protection: unmanaged);
        before.SetPassword("工地-A1-密碼");
        before.SetEnabled(true);
        Assert.False(before.Locked);

        // 系統管理員開啟設定：要先接管（重設固定密碼），之後才算鎖定。
        var protection = new WindowsUnattendedProtection(managedDirectory: _folder.Directory);
        var admin = new UnattendedStore(_folder.ConfigPath, protection: protection);
        Assert.Equal(UnattendedAccess.TakeoverRequired, admin.Access);

        admin.LockForAdministrators("新的-密碼-2026");

        Assert.True(admin.Locked);
        Assert.Equal(UnattendedAccess.Editable, admin.Access);
        Assert.True(admin.Current.Enabled); // 原本的開關沿用
        Assert.Equal(ConfigTrust.Administrators, protection.Classify(_folder.ConfigPath));

        // 原本不是鎖定狀態的資料夾、設定檔與紀錄檔，擁有者都換成 Administrators
        var administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        Assert.Equal(administrators, new DirectoryInfo(_folder.Directory).GetAccessControl().GetOwner(typeof(SecurityIdentifier)));
        Assert.Equal(administrators, new FileInfo(_folder.ConfigPath).GetAccessControl().GetOwner(typeof(SecurityIdentifier)));
        Assert.Equal(administrators, new FileInfo(_folder.AuditPath).GetAccessControl().GetOwner(typeof(SecurityIdentifier)));
    }
}
