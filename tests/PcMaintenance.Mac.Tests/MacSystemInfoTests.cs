using PcMaintenance.Mac.Core.Platform;
using PcMaintenance.Mac.Core.SystemInfo;

namespace PcMaintenance.Mac.Tests;

public class MacSystemInfoTests
{
    private static string Value(IReadOnlyList<InfoSection> sections, string section, string label) =>
        sections.Single(s => s.Title == section).Rows.Single(r => r.Label == label).Value;

    [Fact]
    public void An_Apple_silicon_Mac_is_described_in_Chinese()
    {
        var sections = MacSystemInfo.Parse(DemoData.SystemProfilerJson());

        Assert.Equal(["這台 Mac", "系統", "記憶體", "磁碟", "顯示卡與螢幕", "電池", "網路"], sections.Select(s => s.Title));
        Assert.Equal("Apple M3 Pro", Value(sections, "這台 Mac", "晶片"));
        Assert.Equal("共 12 核（效能核心 6、節能核心 6）", Value(sections, "這台 Mac", "處理器核心"));
        Assert.Equal("2 天 3 小時 41 分", Value(sections, "系統", "已開機"));
        Assert.Equal("已開啟", Value(sections, "系統", "系統完整性保護（SIP）"));
        Assert.Equal("18 GB，LPDDR5，Micron", Value(sections, "記憶體", "容量"));
        Assert.Contains("共 494 GB，可用 188 GB（38%）", Value(sections, "磁碟", "Macintosh HD"));
        Assert.Contains("SSD，內建，健康狀態正常", Value(sections, "磁碟", "Macintosh HD"));
        Assert.Equal("3024 × 1964，更新率 120 Hz，主螢幕", Value(sections, "顯示卡與螢幕", "螢幕：Color LCD"));
        Assert.Equal("良好", Value(sections, "電池", "電池健康"));
        Assert.Equal("143 次", Value(sections, "電池", "充電次數"));
        Assert.Equal("bridge0，未連線", Value(sections, "網路", "Thunderbolt Bridge"));
    }

    [Fact]
    public void An_Intel_Mac_lists_its_processor_and_memory_slots()
    {
        const string json = """
            {
              "SPHardwareDataType": [{ "machine_name": "MacBook Pro", "cpu_type": "6-Core Intel Core i7", "current_processor_speed": "2.6 GHz", "number_processors": 6 }],
              "SPMemoryDataType": [{ "_name": "memory", "is_memory_upgradeable": "No", "_items": [
                { "_name": "BANK 0/ChannelA-DIMM0", "dimm_size": "8 GB", "dimm_type": "DDR4", "dimm_speed": "2667 MHz", "dimm_manufacturer": "Micron" },
                { "_name": "BANK 2/ChannelB-DIMM0", "dimm_size": "empty" } ] }],
              "SPPowerDataType": [{ "_name": "sppower_ac_charger_information" }]
            }
            """;
        var sections = MacSystemInfo.Parse(json);

        Assert.Equal("6-Core Intel Core i7，2.6 GHz", Value(sections, "這台 Mac", "處理器"));
        Assert.Equal("6 核", Value(sections, "這台 Mac", "處理器核心"));
        Assert.Equal("8 GB，DDR4，2667 MHz，Micron", Value(sections, "記憶體", "BANK 0/ChannelA-DIMM0"));
        Assert.Equal("空", Value(sections, "記憶體", "BANK 2/ChannelB-DIMM0"));
        Assert.Equal("不行（焊在主機板上）", Value(sections, "記憶體", "可以升級"));
        Assert.DoesNotContain(sections, s => s.Title == "電池"); // 桌機沒有電池
    }

    [Fact]
    public async Task A_failing_or_slow_system_profiler_gives_a_Chinese_reason()
    {
        var slow = await MacSystemInfo.ReadAsync(new FakeRunner(new CommandResult(-1, "", "", TimedOut: true)));
        Assert.Contains("逾時", slow.Warning);
        var broken = await MacSystemInfo.ReadAsync(new FakeRunner(new CommandResult(0, "not json", "", false)));
        Assert.Contains("無法解讀", broken.Warning);
        var ok = await MacSystemInfo.ReadAsync(new FakeRunner(new CommandResult(0, DemoData.SystemProfilerJson(), "", false)));
        Assert.Null(ok.Warning);
        Assert.NotEmpty(ok.Sections);
    }

    private sealed class FakeRunner(CommandResult result) : ICommandRunner
    {
        public Task<CommandResult> RunAsync(string file, IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct = default) => Task.FromResult(result);
    }
}
