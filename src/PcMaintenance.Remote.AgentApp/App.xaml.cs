using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using System.Windows;
using System.IO;
using PcMaintenance.Remote.Agent.SecureDesktop;
using PcMaintenance.Remote.Agent.Session;
using PcMaintenance.Remote.Core.Discovery;

namespace PcMaintenance.Remote.AgentApp;

/// <summary>啟動參數（測試用；正式使用不帶參數）。</summary>
public sealed record AgentStartup
{
    public IPAddress Bind { get; init; } = IPAddress.Any;
    public int Port { get; init; } = 18010;
    public int DiscoveryPort { get; init; } = LanDiscoveryProtocol.DefaultPort;

    /// <summary>「這台的 IP」改顯示示範位址，只供使用說明書截圖（公開文件不能露出真實位址）。</summary>
    public bool SampleAddresses { get; init; }

    /// <summary>開機時由系統服務帶起（無人值守）時最小化啟動，不打擾使用者。</summary>
    public bool Minimized { get; init; }

    /// <summary>
    /// --bind 127.0.0.1 只接受本機連線（單機測試時不會跳出防火牆詢問）；--port、--discovery-port 改 port；
    /// --sample-addresses 顯示示範位址（說明書截圖用）；--minimized 最小化啟動（服務帶起無人值守用）。
    /// 另有 --unattended-settings：只開無人值守設定視窗（見 <see cref="App.OnStartup"/>）。
    /// </summary>
    public static AgentStartup Parse(string[] args)
    {
        var result = new AgentStartup();
        for (int i = 0; i < args.Length; i++)
        {
            string? value = i + 1 < args.Length ? args[i + 1] : null;
            switch (args[i])
            {
                case "--bind" when IPAddress.TryParse(value, out var ip): result = result with { Bind = ip }; break;
                case "--port" when int.TryParse(value, out int p): result = result with { Port = p }; break;
                case "--discovery-port" when int.TryParse(value, out int d): result = result with { DiscoveryPort = d }; break;
                case "--sample-addresses": result = result with { SampleAddresses = true }; break;
                case "--minimized": result = result with { Minimized = true }; break;
            }
        }
        return result;
    }
}

public partial class App : Application
{
    /// <summary>被控端系統服務啟動安全桌面程式時帶的參數。</summary>
    public const string SecureDesktopHelperArgument = "--secure-desktop-helper";

    private Mutex? _singleInstance;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // 安全桌面程式：由被控端系統服務以系統帳號啟動，沒有視窗、不連網路，只服務同一個工作階段裡的被控端。
        // 不是系統帳號就直接結束（一般權限打不開安全桌面，也不該占用通道名稱）。
        if (e.Args.Contains(SecureDesktopHelperArgument))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            if (!SecureDesktopHelper.RunningAsSystem) { Shutdown(2); return; }
            var store = new UnattendedStore(Path.Combine(WindowsUnattendedProtection.DefaultDirectory, "unattended.json"));
            var helper = new SecureDesktopHelper(new StorePairedControllers(store));
            Task.Run(() => helper.RunAsync(CancellationToken.None))
                .ContinueWith(_ => Dispatcher.BeginInvoke(() => Shutdown()), TaskScheduler.Default);
            return;
        }

        // 「以系統管理員身分開啟設定」另開的程序：只開無人值守設定視窗，不啟動連線服務，
        // 也不占用「只開一個」的名額（一般權限的被控端通常正開著）。
        if (e.Args.Contains(UnattendedWindow.StandaloneArgument))
        {
            var settings = new UnattendedWindow(new UnattendedStore(), standalone: true);
            MainWindow = settings;
            settings.Show();
            return;
        }

        // 同一個使用者只開一個；再點一次就把已開著的視窗叫到前面。
        _singleInstance = new Mutex(true, @"Local\PcMaintenanceRemoteAssistAgent", out bool createdNew);
        if (!createdNew)
        {
            BringExistingToFront();
            Shutdown();
            return;
        }

        var window = new MainWindow(AgentStartup.Parse(e.Args));
        MainWindow = window;
        window.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try { _singleInstance?.ReleaseMutex(); } catch (ApplicationException) { }
        _singleInstance?.Dispose();
        base.OnExit(e);
    }

    private static void BringExistingToFront()
    {
        using var current = Process.GetCurrentProcess();
        foreach (var other in Process.GetProcessesByName(current.ProcessName))
        {
            using (other)
            {
                if (other.Id == current.Id || other.MainWindowHandle == IntPtr.Zero) continue;
                ShowWindow(other.MainWindowHandle, SwRestore);
                SetForegroundWindow(other.MainWindowHandle);
                return;
            }
        }
    }

    private const int SwRestore = 9;

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);
}
