using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32;

namespace PcMaintenance.Remote.AgentSvc;

/// <summary>
/// 「允許服務送出 Ctrl+Alt+Del」的系統原則（SoftwareSASGeneration）。Windows 預設不允許程式產生這組按鍵；
/// 鎖定畫面要求先按 Ctrl+Alt+Del 時，遠端就得靠服務送出。安裝服務時，只有原本沒設定這項原則才開啟，
/// 並記下是我們開的；移除服務時只還原我們開的（網域原則或系統管理員自己設過的不動）。
/// </summary>
internal static class SasPolicy
{
    private const string PolicyKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System";
    private const string PolicyValue = "SoftwareSASGeneration";
    private const string MarkerKey = @"SOFTWARE\PcMaintenance\RemoteAgent";
    private const string MarkerValue = "EnabledSoftwareSasGeneration";

    /// <summary>1＝允許服務送出。</summary>
    private const int Services = 1;

    public static void Enable()
    {
        try
        {
            using var policy = Registry.LocalMachine.CreateSubKey(PolicyKey, writable: true);
            if (policy.GetValue(PolicyValue) is not null) return; // 已有設定（可能是網域原則），尊重它
            policy.SetValue(PolicyValue, Services, RegistryValueKind.DWord);
            using var marker = Registry.LocalMachine.CreateSubKey(MarkerKey, writable: true);
            marker.SetValue(MarkerValue, 1, RegistryValueKind.DWord);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException) { }
    }

    public static void Restore()
    {
        try
        {
            using var marker = Registry.LocalMachine.OpenSubKey(MarkerKey, writable: true);
            if (marker?.GetValue(MarkerValue) is not int set || set != 1) return;
            using (var policy = Registry.LocalMachine.OpenSubKey(PolicyKey, writable: true))
            {
                if (policy?.GetValue(PolicyValue) is int value && value == Services) policy.DeleteValue(PolicyValue, throwOnMissingValue: false);
            }
            marker.DeleteValue(MarkerValue, throwOnMissingValue: false);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException) { }
    }
}

/// <summary>
/// 等安全桌面程式的 Ctrl+Alt+Del 要求並送出（SendSAS 只有服務能呼叫）。事件只有系統帳號能開，
/// 而且必須是這裡新建的——名稱被別的程式先占走時不使用（別人建的事件權限不可信）。
/// 安全桌面程式只在控制端已通過授權時才會設定這個事件；這裡再限制每秒最多一次。
/// </summary>
internal sealed class SasListener : IDisposable
{
    /// <summary>和 <c>PcMaintenance.Remote.Agent.SecureDesktop.SasSignal.EventName</c> 相同。</summary>
    private const string EventName = @"Global\PcMaintRemoteAssist.SendSAS";

    private readonly EventWaitHandle _event;
    private readonly CancellationTokenSource _cts = new();
    private readonly Thread _thread;

    private SasListener(EventWaitHandle handle)
    {
        _event = handle;
        _thread = new Thread(Loop) { IsBackground = true, Name = "sas-listener" };
        _thread.Start();
    }

    public static SasListener? TryStart()
    {
        try
        {
            var security = new EventWaitHandleSecurity();
            var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
            security.SetOwner(system);
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            security.AddAccessRule(new EventWaitHandleAccessRule(system, EventWaitHandleRights.FullControl, AccessControlType.Allow));
            var handle = EventWaitHandleAcl.Create(false, EventResetMode.AutoReset, EventName, out bool createdNew, security);
            if (!createdNew) { handle.Dispose(); return null; }
            return new SasListener(handle);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or WaitHandleCannotBeOpenedException)
        {
            return null; // 不是以系統帳號執行（例如 --console 除錯）
        }
    }

    private void Loop()
    {
        long last = 0;
        var handles = new[] { _event, _cts.Token.WaitHandle };
        while (WaitHandle.WaitAny(handles) == 0)
        {
            long now = Environment.TickCount64;
            if (now - last < 1000) continue;
            last = now;
            try { SendSAS(false); } catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { }
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        _thread.Join(TimeSpan.FromSeconds(2));
        _event.Dispose();
        _cts.Dispose();
    }

    [DllImport("sas.dll")]
    private static extern void SendSAS(bool asUser);
}
