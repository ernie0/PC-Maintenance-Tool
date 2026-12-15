using System.Diagnostics;
using System.IO;

namespace PcMaintenance.App.Services;

/// <summary>
/// 安裝時勾了「安裝遠端協助被控端」，被控端會裝在程式資料夾的 RemoteAgent\ 底下。
/// 被控端一律以登入者的一般權限執行：電腦維護工具以系統管理員身分執行時，改由檔案總管代為開啟，不把權限傳下去。
/// </summary>
public static class RemoteAgentLauncher
{
    public static string AgentPath { get; } = Path.Combine(AppContext.BaseDirectory, "RemoteAgent", "RemoteAssistAgent.exe");

    public static bool Installed => File.Exists(AgentPath);

    /// <summary>開啟被控端；已經開著時被控端會自己把視窗叫到前面。</summary>
    public static void Start(bool elevated)
    {
        var psi = elevated
            ? new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"), $"\"{AgentPath}\"")
            : new ProcessStartInfo(AgentPath) { UseShellExecute = true };
        Process.Start(psi)?.Dispose();
    }
}
