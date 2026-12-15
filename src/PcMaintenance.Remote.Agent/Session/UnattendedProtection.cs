using System.Security.AccessControl;
using System.Security.Principal;

namespace PcMaintenance.Remote.Agent.Session;

/// <summary>無人值守設定檔受保護的程度：看擁有者是誰、還有誰改得動。</summary>
public enum ConfigTrust
{
    /// <summary>別的一般帳號建立、或別的一般帳號改得動：不採用。</summary>
    Untrusted,

    /// <summary>目前這個帳號自己建立、自己能改：只在這個帳號登入時採用。</summary>
    CurrentUser,

    /// <summary>系統管理員建立，一般帳號（含目前這個）改不動：已鎖定。</summary>
    Administrators,
}

/// <summary>
/// 無人值守設定檔的檔案權限把關（<see cref="UnattendedStore"/> 依賴它，測試可替換）。
/// 設定檔放在整台電腦共用的 ProgramData，預設任何登入的人都能在那裡建檔；不把關的話，
/// 一個一般帳號可以先放一份自己的設定，等別人登入時就能不經同意連進別人的桌面。
/// </summary>
public interface IUnattendedProtection
{
    /// <summary>目前程序是否以系統管理員權限（已提權）執行。</summary>
    bool IsElevated { get; }

    /// <summary>
    /// 設定檔是不是放在固定的設定資料夾（系統管理員可以鎖定的位置）；和目前有沒有提權無關。
    /// 放在別處（用環境變數覆寫位置、測試）的設定檔不會被鎖定——不去改不相干資料夾的權限。
    /// </summary>
    bool Manages(string configPath);

    /// <summary>目前程序能不能把這份設定鎖成只有系統管理員能改：要已提權，而且 <see cref="Manages"/>。</summary>
    bool CanLock(string configPath);

    /// <summary>
    /// 讀設定檔（已存在）並判斷可不可信。權限和內容取自同一個開啟的檔案，兩個動作之間檔案不會被換掉。
    /// 不可信時 <paramref name="content"/> 為 null（連內容都不讀）。檔案暫時開不了會丟 IO 例外，呼叫端下次再試。
    /// </summary>
    ConfigTrust Read(string configPath, out string? content);

    /// <summary>目前程序能不能存檔（在資料夾內建檔並取代設定檔）。不改動任何內容。</summary>
    bool CanReplace(string configPath);

    /// <summary>
    /// 把設定檔所在的資料夾鎖成只有系統管理員能改，並備妥一般帳號只能附加的紀錄檔。
    /// 只在 <see cref="CanLock"/> 為 true 時呼叫。
    /// </summary>
    void Lock(string configPath, string auditPath);

    /// <summary>
    /// 把鎖定資料夾裡剛寫好、準備取代設定檔的檔案交給系統管理員（擁有者設成 Administrators、只留繼承來的權限）。
    /// 只在 <see cref="CanLock"/> 為 true 時呼叫。
    /// </summary>
    void Seal(string filePath);
}

/// <summary>以 Windows 檔案權限（擁有者＋DACL）實作的把關。</summary>
public sealed class WindowsUnattendedProtection : IUnattendedProtection
{
    // 檔案上「改得動內容或權限」的存取權：寫入、附加、刪除、改權限、取得擁有權，以及對應的泛用權限。
    private const int FileDangerous = 0x2 | 0x4 | 0x10000 | 0x40000 | 0x80000 | 0x40000000 | 0x10000000;

    // 資料夾上「能換掉裡面檔案」的存取權：刪除子項目、刪除（改名搬走）、改權限、取得擁有權。
    // 在資料夾裡「新增檔案」不算：新增的檔案擁有者是新增的人，會被設定檔本身的檢查擋下。
    private const int DirectoryDangerous = 0x40 | 0x10000 | 0x40000 | 0x80000 | 0x10000000;

    private const string TrustedInstallerSid = "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";
    private static readonly SecurityIdentifier OwnerRights = new("S-1-3-4");
    private static readonly SecurityIdentifier LocalSystem = new(WellKnownSidType.LocalSystemSid, null);
    private static readonly SecurityIdentifier Administrators = new(WellKnownSidType.BuiltinAdministratorsSid, null);
    private static readonly SecurityIdentifier Users = new(WellKnownSidType.BuiltinUsersSid, null);

    /// <summary>紀錄檔超過這個大小時，系統管理員存檔會順手只留最後一段。</summary>
    internal const long AuditTrimThreshold = 1024 * 1024;

    /// <summary>固定的設定資料夾（ProgramData）。只有這裡會被自動鎖定。</summary>
    public static string DefaultDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "PcMaintenance", "RemoteAgent");

    private readonly SecurityIdentifier _currentUser;
    private readonly string _managedDirectory;

    /// <param name="managedDirectory">會被自動鎖定的資料夾；不給就是 <see cref="DefaultDirectory"/>（測試才需要指定）。</param>
    public WindowsUnattendedProtection(string? managedDirectory = null)
    {
        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        _currentUser = identity.User ?? new SecurityIdentifier(WellKnownSidType.NullSid, null);
        IsElevated = new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        _managedDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(managedDirectory ?? DefaultDirectory));
    }

    public bool IsElevated { get; }

    public bool Manages(string configPath) =>
        string.Equals(DirectoryOf(configPath), _managedDirectory, StringComparison.OrdinalIgnoreCase);

    public bool CanLock(string configPath) => IsElevated && Manages(configPath);

    private static string DirectoryOf(string path) =>
        Path.TrimEndingDirectorySeparator(Path.GetDirectoryName(Path.GetFullPath(path)) ?? "");

    public ConfigTrust Read(string configPath, out string? content)
    {
        content = null;
        string full = Path.GetFullPath(configPath);
        string directory = Path.GetDirectoryName(full) ?? "";

        // 連結（符號連結、Junction）可以被建立它的人改指到別處，不採用。
        if (File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint)) return ConfigTrust.Untrusted;
        if (File.GetAttributes(full).HasFlag(FileAttributes.ReparsePoint)) return ConfigTrust.Untrusted;

        // 允許別人同時讀、或用「寫新檔再取代」的方式存檔（FileShare.Delete），但開著的這一份不會被改。
        using var stream = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        try
        {
            byte[] fileSd = stream.GetAccessControl().GetSecurityDescriptorBinaryForm();
            ConfigTrust trust = Classify(new RawSecurityDescriptor(fileSd, 0), _currentUser, isDirectory: false);
            if (trust == ConfigTrust.Untrusted) return ConfigTrust.Untrusted;

            byte[] directorySd = new DirectoryInfo(directory)
                .GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access)
                .GetSecurityDescriptorBinaryForm();
            ConfigTrust directoryTrust = Classify(new RawSecurityDescriptor(directorySd, 0), _currentUser, isDirectory: true);
            trust = (ConfigTrust)Math.Min((int)trust, (int)directoryTrust);
            if (trust == ConfigTrust.Untrusted) return ConfigTrust.Untrusted;

            using var reader = new StreamReader(stream, global::System.Text.Encoding.UTF8);
            content = reader.ReadToEnd();
            return trust;
        }
        catch (Exception ex) when (ex is not IOException and not UnauthorizedAccessException)
        {
            // 權限資訊看不懂（格式異常等）：當作不可信。
            content = null;
            return ConfigTrust.Untrusted;
        }
    }

    /// <summary>只判斷可不可信（不需要內容時用）。檔案不存在或開不了也算不可信。</summary>
    public ConfigTrust Classify(string configPath)
    {
        try { return Read(configPath, out _); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return ConfigTrust.Untrusted; }
    }

    /// <summary>
    /// 依安全描述元判斷：擁有者必須是系統管理員或目前帳號，而且除了系統管理員與目前帳號之外，沒有人改得動。
    /// 擁有者是系統管理員、連目前帳號都改不動時才算「已鎖定」。
    /// </summary>
    internal static ConfigTrust Classify(RawSecurityDescriptor descriptor, SecurityIdentifier currentUser, bool isDirectory)
    {
        SecurityIdentifier? owner = descriptor.Owner;
        if (owner is null) return ConfigTrust.Untrusted;

        bool ownerIsAdministrator = IsAdministrator(owner);
        bool ownerIsCurrentUser = owner.Equals(currentUser);
        if (!ownerIsAdministrator && !ownerIsCurrentUser) return ConfigTrust.Untrusted;

        // 沒有 DACL 代表任何人都有完全控制。
        RawAcl? dacl = descriptor.DiscretionaryAcl;
        if (dacl is null || (descriptor.ControlFlags & ControlFlags.DiscretionaryAclPresent) == 0)
            return ConfigTrust.Untrusted;

        int dangerous = isDirectory ? DirectoryDangerous : FileDangerous;
        // 擁有者一定改得了權限，所以擁有者是目前帳號就等於目前帳號改得動。
        bool currentUserCanChange = ownerIsCurrentUser;

        foreach (GenericAce generic in dacl)
        {
            if (generic is not QualifiedAce ace)
                return ConfigTrust.Untrusted; // 不認得的項目型別，保守處理
            if (ace.AceQualifier != AceQualifier.AccessAllowed) continue;
            if ((ace.AceFlags & AceFlags.InheritOnly) != 0) continue; // 只給子項目繼承、不作用在自己身上
            if ((ace.AccessMask & dangerous) == 0) continue;

            SecurityIdentifier who = ace.SecurityIdentifier;
            if (IsAdministrator(who)) continue;
            if (who.Equals(OwnerRights))
            {
                if (ownerIsCurrentUser) currentUserCanChange = true;
                continue; // 擁有者已確認是系統管理員或目前帳號
            }
            if (who.Equals(currentUser))
            {
                currentUserCanChange = true;
                continue;
            }
            return ConfigTrust.Untrusted; // 別的帳號或群組（例如 Users、Everyone）改得動
        }

        return ownerIsAdministrator && !currentUserCanChange ? ConfigTrust.Administrators : ConfigTrust.CurrentUser;
    }

    private static bool IsAdministrator(SecurityIdentifier sid) =>
        sid.Equals(LocalSystem) || sid.Equals(Administrators) ||
        string.Equals(sid.Value, TrustedInstallerSid, StringComparison.Ordinal);

    public bool CanReplace(string configPath)
    {
        try
        {
            string full = Path.GetFullPath(configPath);
            string directory = Path.GetDirectoryName(full) ?? "";
            // 資料夾還不存在：第一次儲存時才建立（建不了會在儲存當下報錯）。
            if (!Directory.Exists(directory)) return true;

            // 存檔的作法是「在資料夾內寫暫存檔，再取代設定檔」，所以照同樣的動作試：建得了檔、刪得了舊檔。
            string probe = Path.Combine(directory, ".probe-" + Guid.NewGuid().ToString("N"));
            using (new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose)) { }

            if (File.Exists(full))
            {
                using FileStream existing = new FileInfo(full).Create(FileMode.Open,
                    FileSystemRights.ReadData | FileSystemRights.Delete,
                    FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.None, null!);
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public void Lock(string configPath, string auditPath)
    {
        if (!CanLock(configPath))
            throw new UnauthorizedAccessException("鎖定設定需要系統管理員權限。");

        string directory = DirectoryOf(configPath);
        Directory.CreateDirectory(directory);
        var info = new DirectoryInfo(directory);

        // 擁有者改成 Administrators（原本可能是先建立資料夾的一般帳號；擁有者永遠改得回權限，所以一定要換掉）。
        var security = new DirectorySecurity();
        security.SetOwner(Administrators);
        ApplyLockedRules(security);
        info.SetAccessControl(security);

        // 之前存檔中斷留下的暫存檔不沿用（只清自己的：設定檔名或紀錄檔名開頭的 .tmp）。
        string[] ownPrefixes = [Path.GetFileName(configPath) + ".", Path.GetFileName(auditPath) + "."];
        foreach (string leftover in Directory.EnumerateFiles(directory, "*.tmp"))
        {
            string name = Path.GetFileName(leftover);
            if (!ownPrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))) continue;
            try { File.Delete(leftover); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        EnsureAppendOnlyAudit(auditPath);
    }

    /// <summary>
    /// 鎖定後紀錄檔只有系統管理員改得動，被控端（一般權限）只能附加，滿了就不再記。
    /// 由系統服務（系統帳號）定時呼叫：設定已鎖定、紀錄檔超過整理門檻時，只留最後一段並重新套上「Users 只能附加」。
    /// 傳回有沒有整理；沒有權限、沒鎖定或還不夠大都不做。
    /// </summary>
    public bool MaintainLockedAudit(string configPath, string auditPath)
    {
        if (!IsElevated || !Manages(configPath) || Classify(configPath) != ConfigTrust.Administrators) return false;
        var file = new FileInfo(auditPath);
        if (!file.Exists || file.Length <= AuditTrimThreshold) return false;
        EnsureAppendOnlyAudit(auditPath);
        return true;
    }

    public void Seal(string filePath)
    {
        if (!CanLock(filePath))
            throw new UnauthorizedAccessException("鎖定設定需要系統管理員權限。");
        new FileInfo(filePath).SetAccessControl(AdministratorOwned());
    }

    /// <summary>
    /// 擁有者是 Administrators、只留從鎖定資料夾繼承來的權限。
    /// 擁有者明確指定，不依賴「提權後建立的檔案預設歸 Administrators」這個系統預設：擁有者如果是某個人的帳號，
    /// 那個帳號不提權也改得回權限，而且別的帳號登入時會把這份設定判為不可信。
    /// </summary>
    private static FileSecurity AdministratorOwned()
    {
        var security = new FileSecurity();
        security.SetOwner(Administrators);
        security.SetAccessRuleProtection(isProtected: false, preserveInheritance: true);
        return security;
    }

    /// <summary>
    /// 鎖定後的資料夾權限：關閉繼承，只留 SYSTEM 與 Administrators 完全控制、Users 讀取。
    /// 被控端以登入的使用者身分執行，所以一般帳號要讀得到，但不能寫、不能建檔、不能刪。
    /// </summary>
    internal static void ApplyLockedRules(DirectorySecurity security)
    {
        const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(LocalSystem, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(Administrators, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(Users, FileSystemRights.ReadAndExecute, inherit, PropagationFlags.None, AccessControlType.Allow));
    }

    /// <summary>紀錄檔另外給 Users「只能附加」：被控端記得進去，但改不了、刪不掉既有紀錄。</summary>
    internal static void AllowAppendOnly(FileSecurity security) =>
        security.AddAccessRule(new FileSystemAccessRule(Users,
            FileSystemRights.AppendData | FileSystemRights.Synchronize, AccessControlType.Allow));

    /// <summary>
    /// 備妥鎖定資料夾裡的紀錄檔。原本的檔案如果不是系統管理員的、或已經太大，就換一個新檔
    /// （一般帳號可能還握著舊檔開啟中的控制代碼，換新檔後那個控制代碼就碰不到現用的紀錄）。
    /// </summary>
    private static void EnsureAppendOnlyAudit(string auditPath)
    {
        var file = new FileInfo(auditPath);
        bool reuse = false;
        if (file.Exists && file.Length <= AuditTrimThreshold)
        {
            SecurityIdentifier? owner = file.GetAccessControl(AccessControlSections.Owner)
                .GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
            reuse = owner is not null && IsAdministrator(owner);
        }

        if (!reuse)
        {
            byte[] keep = file.Exists ? UnattendedAudit.ReadTail(auditPath, UnattendedAudit.TrimKeepBytes) : [];
            string fresh = auditPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllBytes(fresh, keep);
            File.Move(fresh, auditPath, overwrite: true);
            file = new FileInfo(auditPath);
        }

        // 擁有者是 Administrators、只留繼承來的權限，再加上 Users 只能附加。
        FileSecurity security = AdministratorOwned();
        AllowAppendOnly(security);
        file.SetAccessControl(security);
    }
}
