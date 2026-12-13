// 遠端協助 被控端系統服務主機（session 0 / LocalSystem）。
// 工作：持續確保使用中的互動桌面工作階段裡有一個 RemoteAssistAgent.exe 在跑（最小化啟動），
//       登入／切換使用者後自動把被控端重新丟進新的工作階段。使用者手動開著的被控端會被尊重、不重複啟動。
// 用途：無人電腦開機後即可被無人值守連入、跨工作階段不中斷。
// 限制：尚無使用者登入的登入畫面、鎖定畫面與 UAC 安全桌面，受 OS 權限限制，這個服務不保證看得到，
//       需以 SYSTEM 實機登入測試，本機單工作階段無法驗證。
// CLI：--install / --uninstall（需系統管理員）、--console（前景除錯跑）。
using System.Diagnostics;
using System.ServiceProcess;
using PcMaintenance.Remote.AgentSvc;

const string ServiceName = "PcMaintRemoteAssistSvc";
const string DisplayName = "遠端協助 被控端服務";
const string AgentExe = "RemoteAssistAgent.exe";

string baseDir = AppContext.BaseDirectory;
// 服務可能和被控端放同一層，也可能在 service\ 子資料夾；兩種都找得到。
string agentPath = FindAgent(baseDir);
string svcExe = Environment.ProcessPath ?? Path.Combine(baseDir, "RemoteAssistAgentService.exe");

static string FindAgent(string baseDir)
{
    string here = Path.Combine(baseDir, AgentExe);
    if (File.Exists(here)) return here;
    string parent = Path.Combine(Directory.GetParent(baseDir)?.FullName ?? baseDir, AgentExe);
    return parent;
}

string mode = args.Length > 0 ? args[0].ToLowerInvariant() : "";

switch (mode)
{
    case "--install":
        Run("sc.exe", $"create {ServiceName} binPath= \"{svcExe}\" start= auto DisplayName= \"{DisplayName}\"");
        Run("sc.exe", $"description {ServiceName} \"遠端協助被控端：開機即在背景待命，讓已配對的電腦可無人值守連入。\"");
        Run("sc.exe", $"start {ServiceName}");
        return 0;
    case "--uninstall":
        Run("sc.exe", $"stop {ServiceName}");
        Run("sc.exe", $"delete {ServiceName}");
        return 0;
    case "--console":
        using (var cts = new CancellationTokenSource())
        {
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
            var sup = new Supervisor(agentPath);
            sup.Start();
            Console.WriteLine($"[console] 監督中，agent={agentPath}。Ctrl+C 結束。");
            try { Task.Delay(Timeout.Infinite, cts.Token).Wait(); } catch { }
            sup.Stop();
        }
        return 0;
    default:
        ServiceBase.Run(new AgentService(ServiceName, agentPath));
        return 0;
}

static void Run(string file, string args)
{
    var psi = new ProcessStartInfo(file, args) { UseShellExecute = false, CreateNoWindow = true };
    using var p = Process.Start(psi);
    p?.WaitForExit();
}

/// <summary>
/// 確保使用中工作階段裡有一個被控端在跑。檢查時以「使用中工作階段裡有沒有 RemoteAssistAgent 程序」為準
/// （不只看自己啟動的那個），所以使用者手動開著的被控端會被尊重、不會重複啟動或互搶單一執行個體。
/// </summary>
internal sealed class Supervisor
{
    private readonly string _agentPath;
    private readonly string _agentProcessName;
    private readonly object _lock = new();
    private CancellationTokenSource? _cts;
    private Task? _loop;

    public Supervisor(string agentPath)
    {
        _agentPath = agentPath;
        _agentProcessName = Path.GetFileNameWithoutExtension(agentPath);
    }

    public void Start()
    {
        _cts = new CancellationTokenSource();
        _loop = Task.Run(() => LoopAsync(_cts.Token));
    }

    public void Stop()
    {
        try { _cts?.Cancel(); } catch { }
        try { _loop?.Wait(3000); } catch { }
    }

    /// <summary>工作階段變更（登入／解鎖／切換）時，下一輪會重新把被控端丟進新的使用中工作階段。</summary>
    public void OnSessionChanged() { /* 迴圈每 3 秒會自行偵測使用中工作階段並補上，不需額外動作 */ }

    private async Task LoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { EnsureRunning(); } catch { /* 下一輪重試 */ }
            try { await Task.Delay(3000, ct); } catch { break; }
        }
    }

    private void EnsureRunning()
    {
        lock (_lock)
        {
            int active = SessionLauncher.ActiveConsoleSessionId();
            if (active < 0) return; // 沒有使用中的主控台工作階段（例如沒人登入）
            if (AgentRunningIn(active)) return; // 已經有被控端在跑（可能是使用者自己開的），不重複啟動
            SessionLauncher.LaunchInActiveSession(_agentPath, "--minimized");
        }
    }

    private bool AgentRunningIn(int sessionId)
    {
        foreach (var p in Process.GetProcessesByName(_agentProcessName))
        {
            using (p)
            {
                try { if (p.SessionId == sessionId) return true; }
                catch { /* 程序剛結束，略過 */ }
            }
        }
        return false;
    }
}

internal sealed class AgentService : ServiceBase
{
    private readonly Supervisor _sup;

    public AgentService(string name, string agentPath)
    {
        ServiceName = name;
        CanHandleSessionChangeEvent = true;
        CanShutdown = true;
        _sup = new Supervisor(agentPath);
    }

    protected override void OnStart(string[] args) => _sup.Start();
    protected override void OnStop() => _sup.Stop();
    protected override void OnShutdown() => _sup.Stop();

    protected override void OnSessionChange(SessionChangeDescription change)
    {
        switch (change.Reason)
        {
            case SessionChangeReason.ConsoleConnect:
            case SessionChangeReason.SessionLogon:
            case SessionChangeReason.SessionUnlock:
            case SessionChangeReason.RemoteConnect:
                _sup.OnSessionChanged();
                break;
        }
    }
}
