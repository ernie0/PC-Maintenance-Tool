using Avalonia;
using PcMaintenance.Mac.Core.Inventory;
using PcMaintenance.Mac.Core.Platform;

namespace PcMaintenance.Mac;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        // 背景執行（自動維護的登入項目）與指令列匯出：不開視窗
        if (args is ["--auto"]) return RunHeadless(services => MacAutoRun.RunAsync(services.Settings, services.Log, services.Commands, MacPaths.AppData, DateTimeOffset.Now));
        if (args is ["--export", var folder]) return RunHeadless(async services =>
        {
            var files = await MacExport.WriteAsync(folder, services.Commands, DateTime.Now);
            foreach (var f in files) Console.WriteLine(f);
            return 0;
        });

        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .With(new MacOSPlatformOptions { ShowInDock = true })
            .LogToTrace()
            .StartWithClassicDesktopLifetime(args);
        return 0;
    }

    private static int RunHeadless(Func<AppServices, Task<int>> work)
    {
        var services = AppServices.Create();
        try
        {
            return work(services).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            services.Log.Error("背景執行失敗", ex);
            Console.Error.WriteLine(PcMaintenance.Core.Common.UserMessage.For(ex));
            return 1;
        }
    }
}
