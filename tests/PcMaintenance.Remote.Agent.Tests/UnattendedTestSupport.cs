using System.Security.AccessControl;
using System.Security.Principal;
using PcMaintenance.Remote.Agent.Session;

namespace PcMaintenance.Remote.Agent.Tests;

/// <summary>可以手動撥動的時鐘。</summary>
internal sealed class TestClock : TimeProvider
{
    public DateTimeOffset Now { get; set; } = new(2026, 12, 13, 9, 0, 0, TimeSpan.Zero);
    public override DateTimeOffset GetUtcNow() => Now;
}

internal static class TestIdentity
{
    public static bool IsElevated
    {
        get
        {
            using WindowsIdentity identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
    }
}

/// <summary>
/// 只在「沒有提權」時執行：這些測試把資料夾權限設成鎖定後的樣子，再用目前的一般身分去試。
/// 提權執行（例如 CI）時 Administrators 的允許項目會生效，模擬不成立，所以略過。
/// </summary>
public sealed class NonElevatedFactAttribute : FactAttribute
{
    public NonElevatedFactAttribute()
    {
        if (TestIdentity.IsElevated) Skip = "要以一般權限執行（提權後鎖定的資料夾仍然寫得進去，模擬不成立）";
    }
}

/// <summary>只在「已提權」時執行：真的把擁有者改成 Administrators 並鎖定，一般權限做不到。</summary>
public sealed class ElevatedFactAttribute : FactAttribute
{
    public ElevatedFactAttribute()
    {
        if (!TestIdentity.IsElevated) Skip = "要以系統管理員權限執行（改擁有者需要提權；CI 會跑到）";
    }
}

/// <summary>每個測試自己的設定資料夾；結束時還原權限並刪除。</summary>
internal sealed class UnattendedTestFolder : IDisposable
{
    private string? _originalAccess;

    public UnattendedTestFolder()
    {
        Directory = Path.Combine(Path.GetTempPath(), "pcm-unattended-" + Guid.NewGuid().ToString("N"));
        DirectoryInfo info = System.IO.Directory.CreateDirectory(Directory);

        // 暫存資料夾可能繼承了別的帳號的寫入權（例如沙箱工具加的群組），放在那裡的設定檔會被正確地判為不可信。
        // 測試資料夾只留 SYSTEM、Administrators 與自己，和自己在 ProgramData 底下建立的資料夾情形相同。
        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        SecurityIdentifier[] allowed =
        [
            new(WellKnownSidType.LocalSystemSid, null),
            new(WellKnownSidType.BuiltinAdministratorsSid, null),
            identity.User!,
        ];
        foreach (SecurityIdentifier sid in allowed)
            security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        info.SetAccessControl(security);
    }

    public string Directory { get; }
    public string ConfigPath => Path.Combine(Directory, "unattended.json");
    public string AuditPath => Path.Combine(Directory, "unattended-access.log");

    /// <summary>
    /// 套上系統管理員鎖定後的權限（和正式程式用同一組規則）。資料夾的擁有者仍是目前帳號，
    /// 但目前帳號沒有提權、只剩 Users 的讀取權，所以和一般帳號面對鎖定資料夾的情形相同。
    /// </summary>
    public void Lock()
    {
        var info = new DirectoryInfo(Directory);
        _originalAccess ??= info.GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access);

        // 鎖定時紀錄檔由系統管理員備妥：存在，而且一般帳號只能附加。
        if (!File.Exists(AuditPath)) File.WriteAllBytes(AuditPath, []);

        var security = new DirectorySecurity();
        WindowsUnattendedProtection.ApplyLockedRules(security);
        info.SetAccessControl(security);

        // 擁有者改得了自己檔案的權限，所以資料夾鎖定後這裡仍設得上去。
        var fileSecurity = new FileSecurity();
        fileSecurity.SetAccessRuleProtection(isProtected: false, preserveInheritance: true);
        WindowsUnattendedProtection.AllowAppendOnly(fileSecurity);
        new FileInfo(AuditPath).SetAccessControl(fileSecurity);
    }

    public void Unlock()
    {
        if (_originalAccess is null) return;
        var security = new DirectorySecurity();
        security.SetSecurityDescriptorSddlForm(_originalAccess, AccessControlSections.Access);
        new DirectoryInfo(Directory).SetAccessControl(security);
    }

    public void Dispose()
    {
        try
        {
            Unlock();
            System.IO.Directory.Delete(Directory, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}

/// <summary>可以指定各種情況的權限把關（測不可信的設定檔、提權後的流程）。</summary>
internal sealed class FakeProtection : IUnattendedProtection
{
    public bool IsElevated { get; set; }
    public bool Lockable { get; set; }
    public ConfigTrust Trust { get; set; } = ConfigTrust.CurrentUser;
    public bool Replaceable { get; set; } = true;
    public int LockCalls { get; private set; }
    public int SealCalls { get; private set; }

    public bool Manages(string configPath) => Lockable;
    public bool CanLock(string configPath) => Lockable;
    public ConfigTrust Read(string configPath, out string? content)
    {
        content = Trust == ConfigTrust.Untrusted ? null : File.ReadAllText(configPath);
        return Trust;
    }
    public bool CanReplace(string configPath) => Replaceable;

    public void Lock(string configPath, string auditPath)
    {
        LockCalls++;
        Trust = ConfigTrust.Administrators; // 鎖定後就是系統管理員的設定
    }

    public void Seal(string filePath) => SealCalls++;
}
