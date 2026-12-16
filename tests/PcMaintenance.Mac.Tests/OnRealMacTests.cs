using PcMaintenance.Mac.Core.Platform;
using PcMaintenance.Mac.Core.SystemInfo;

namespace PcMaintenance.Mac.Tests;

/// <summary>只在真的 macOS 上跑（GitHub Actions 的 macOS 主機）：實際呼叫 system_profiler 與系統垃圾桶。</summary>
public sealed class MacOnlyFactAttribute : FactAttribute
{
    public MacOnlyFactAttribute()
    {
        if (!OperatingSystem.IsMacOS()) Skip = "只在 macOS 上執行";
    }
}

public class OnRealMacTests
{
    [MacOnlyFact]
    public async Task System_profiler_on_this_Mac_is_read_and_described()
    {
        var report = await MacSystemInfo.ReadAsync(new CommandRunner());
        Assert.Null(report.Warning);
        Assert.Contains(report.Sections, s => s.Title == "這台 Mac");
        Assert.Contains(report.Sections, s => s.Title == "系統" && s.Rows.Any(r => r.Label == "作業系統" && r.Value.StartsWith("macOS")));
        Assert.Contains(report.Sections, s => s.Title == "磁碟");
    }

    [MacOnlyFact]
    public void A_file_goes_to_the_system_trash()
    {
        string folder = Path.Combine(Path.GetTempPath(), "pcmaint-trash-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        string file = Path.Combine(folder, "要丟掉的測試檔.txt");
        File.WriteAllText(file, "測試");
        try
        {
            Assert.True(MacTrash.MoveToTrash(file));
            Assert.False(File.Exists(file));
        }
        finally { Directory.Delete(folder, recursive: true); }
    }
}
