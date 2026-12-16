using PcMaintenance.Mac.Core.Performance;
using PcMaintenance.Mac.Core.Platform;
using PcMaintenance.Mac.Core.Processes;

namespace PcMaintenance.Mac.Tests;

public class MacProcessMemoryTests
{
    private const string Ps = """
            1     0     0   0.1  12000 /sbin/launchd
          400     1   501  12.5 512000 /Applications/Google Chrome.app/Contents/MacOS/Google Chrome
          410   400   501  30.0 900000 /Applications/Google Chrome.app/Contents/Frameworks/Google Chrome Framework.framework/Versions/1/Helpers/Google Chrome Helper (Renderer).app/Contents/MacOS/Google Chrome Helper (Renderer)
          420     1   501   0.0  80000 /System/Library/CoreServices/loginwindow.app/Contents/MacOS/loginwindow
          430     1   501   1.0  20000 /usr/local/bin/node
          440     1     0   2.0  40000 /usr/libexec/logd
          bad line
        """;

    [Fact]
    public void Ps_output_is_grouped_by_app_like_activity_monitor()
    {
        var procs = MacProcesses.ParsePs(Ps);
        Assert.Equal(6, procs.Count);
        Assert.Equal(512000L * 1024, procs[1].MemoryBytes);

        var groups = MacProcesses.Group(procs, currentUid: 501, selfPid: 999);
        var chrome = groups.Single(g => g.Name == "Google Chrome");
        Assert.Equal(2, chrome.Processes.Count); // 輔助程序併進主 App
        Assert.Equal(42.5, chrome.Cpu, 3);
        Assert.Equal(400, chrome.Main.Pid);
        Assert.True(chrome.CanEnd);

        Assert.False(groups.Single(g => g.Name == "loginwindow").CanEnd); // 結束會登出
        Assert.False(groups.Single(g => g.Name == "launchd").CanEnd);
        var self = MacProcesses.Group(procs, 501, selfPid: 430).Single(g => g.Name == "node");
        Assert.True(self.IsSelf);
        Assert.Contains("電腦維護工具自己", MacProcesses.End(self, force: true));
        var logd = groups.Single(g => g.Name == "logd");
        Assert.False(logd.IsMine);
        Assert.Contains("沒有權限", MacProcesses.End(logd, force: false));
        var node = groups.Single(g => g.Name == "node");
        Assert.False(node.IsApp);
        Assert.True(node.CanEnd);
    }

    [Fact]
    public void Memory_is_split_the_same_way_as_activity_monitor()
    {
        const string vm = """
            Mach Virtual Memory Statistics: (page size of 16384 bytes)
            Pages free:                               10000.
            Pages active:                            300000.
            Pages wired down:                         100000.
            Pages purgeable:                           20000.
            "Translation faults":                 123456789.
            File-backed pages:                       150000.
            Anonymous pages:                         320000.
            Pages occupied by compressor:             50000.
            """;
        const string sysctl = """
            hw.memsize: 17179869184
            kern.memorystatus_vm_pressure_level: 2
            vm.swapusage: total = 2048.00M  used = 1536.50M  free = 511.50M  (encrypted)
            kern.boottime: { sec = 1765000000, usec = 123 } Sat Dec  6 06:26:40 2025
            """;
        var m = MacMemory.Build(vm, sysctl);
        const long page = 16384;
        Assert.Equal(17179869184, m.Total);
        Assert.Equal(300000 * page, m.App);           // 匿名 − 可清除
        Assert.Equal(100000 * page, m.Wired);
        Assert.Equal(50000 * page, m.Compressed);
        Assert.Equal(170000 * page, m.Cached);         // 檔案 + 可清除
        Assert.Equal(450000 * page, m.Used);
        Assert.Equal(2048L * 1024 * 1024, m.SwapTotal);
        Assert.Equal((long)(1536.5 * 1024 * 1024), m.SwapUsed);
        Assert.Equal(MemoryPressure.Warning, m.Pressure);
        Assert.Equal("偏高", m.PressureText);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1765000000), m.BootTime);
        Assert.Contains("還在系統能應付的範圍", MacMemory.Advice(m, "Google Chrome"));
        Assert.Contains("Google Chrome", MacMemory.Advice(m with { Pressure = MemoryPressure.Critical }, "Google Chrome"));
    }

    [Fact]
    public void Cpu_usage_is_the_busy_share_between_samples_even_when_counters_wrap()
    {
        var samples = new Queue<CpuTicks?>([new CpuTicks(100, 50, 850, 0), new CpuTicks(400, 150, 1450, 0), new CpuTicks(uint.MaxValue - 10, 0, 0, 0), new CpuTicks(89, 0, 100, 0)]);
        var sampler = new CpuSampler(() => samples.Dequeue());
        Assert.Null(sampler.Sample());
        Assert.Equal(40, sampler.Sample()!.Value, 3); // 忙 400 / 共 1000
        sampler.Sample();
        Assert.Equal(50, sampler.Sample()!.Value, 3); // 計數繞回：忙 100 / 共 200
    }
}
