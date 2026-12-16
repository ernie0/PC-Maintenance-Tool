using PcMaintenance.Core.Common;
using PcMaintenance.Core.Inventory;
using PcMaintenance.Core.Journal;
using PcMaintenance.Mac.Core.DiskTools;
using PcMaintenance.Mac.Core.Health;
using PcMaintenance.Mac.Core.Inventory;
using PcMaintenance.Mac.Core.Journal;
using PcMaintenance.Mac.Core.Platform;
using PcMaintenance.Mac.Core.SystemInfo;
using PcMaintenance.Mac.Core.Uninstall;

namespace PcMaintenance.Mac.Tests;

public sealed class MacPhase3Tests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mac-p3-" + Guid.NewGuid().ToString("N"));

    public MacPhase3Tests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    private static readonly DateTime Now = new(2026, 12, 16, 10, 0, 0);

    [Fact]
    public void System_profiler_facts_are_read()
    {
        var f = MacFacts.Parse(DemoData.SystemProfilerJson());

        Assert.Equal("macOS 15.5", f.Os);
        Assert.Equal("24F74", f.Build);
        Assert.True(f.SipEnabled);
        Assert.Equal(new TimeSpan(2, 3, 41, 0), f.Uptime);
        Assert.Contains(f.UserVolumes, v => v.MountPoint == "/" && v.Smart == "Verified" && v.Free > 0);
        Assert.Equal(94, f.BatteryMaxPercent);
        Assert.NotEmpty(f.Network);
    }

    [Fact]
    public void Security_states_are_parsed_and_unknown_stays_unknown()
    {
        Assert.False(MacSecurity.ParseFileVault("FileVault is Off."));
        Assert.True(MacSecurity.ParseFileVault("FileVault is On."));
        Assert.True(MacSecurity.ParseFirewall("Firewall is enabled. (State = 1)"));
        Assert.False(MacSecurity.ParseFirewall("Firewall is disabled. (State = 0)"));
        Assert.True(MacSecurity.ParseGatekeeper("assessments enabled"));
        Assert.Null(MacSecurity.ParseGatekeeper(""));
        Assert.Equal(["FileVault 磁碟加密未開啟", "系統完整性保護已關閉"], new MacSecurity(false, true, true).Concerns(false));
    }

    [Fact]
    public void Last_macOS_update_ignores_other_installs()
    {
        const string json = """
            {"SPInstallHistoryDataType":[
              {"_name":"macOS Sequoia 15.1","install_date":"2026-10-01T02:00:00Z","package_source":"package_source_apple"},
              {"_name":"Background Security Improvement","install_date":"2026-11-01T02:00:00Z","package_source":"package_source_apple"},
              {"_name":"macOS Sequoia 15.9","install_date":"2026-12-01T02:00:00Z","package_source":"package_source_other"}]}
            """;
        Assert.Equal(new DateTime(2026, 10, 1, 2, 0, 0, DateTimeKind.Utc).ToLocalTime(), MacUpdates.LastOsUpdate(json));

        var pending = MacUpdates.ParsePending("* Label: macOS Sequoia 15.6-24G84\n\tTitle: macOS Sequoia 15.6, Version: 15.6, Size: 1820000KiB,\n");
        Assert.Equal(["macOS Sequoia 15.6"], pending);
    }

    [Fact]
    public void Checks_put_problems_first_with_next_steps()
    {
        var facts = MacFacts.Parse(DemoData.SystemProfilerJson());
        var results = MacChecks.Evaluate(new MacHealthInput
        {
            Facts = facts with { SipEnabled = false },
            Security = new MacSecurity(false, true, true),
            PendingUpdates = [],
            Backup = new MacBackup(PcMaintenance.Core.SystemInfo.BackupStatus.NothingFound, null),
            Now = Now,
        });

        Assert.Equal(CheckState.Problem, results[0].State);
        Assert.Equal("系統完整性保護", results[0].Title);
        Assert.Contains(results, r => r.Title.StartsWith("磁碟加密") && r.State == CheckState.Advice && r.NextStep is not null);
        Assert.Contains(results, r => r.Title == "備份" && r.State == CheckState.Advice);
        Assert.Contains(results, r => r.Title == "macOS 更新" && r.State == CheckState.Ok);
    }

    [Fact]
    public void A_Mac_export_is_read_by_the_multi_computer_summary()
    {
        var facts = MacFacts.Parse(DemoData.SystemProfilerJson());
        var row = MacExport.SystemRow(facts, new MacSecurity(false, true, true), Now.AddDays(-74), new MacBackup("沒有偵測到", null), Now);
        Assert.Equal(MacExport.SystemHeader.Length, row.Length);

        var name = MacExport.SafeName(facts.ComputerName);
        CsvFile.Write(Path.Combine(_dir, InventoryExport.DefaultFileName(InventoryExport.SystemKind, name, Now)), MacExport.SystemHeader, [row]);
        var app = new MacApp { Name = "LINE", Path = "/Applications/LINE.app", Version = "9.4.1", IsAppStore = true };
        CsvFile.Write(Path.Combine(_dir, InventoryExport.DefaultFileName(InventoryExport.SoftwareKind, name, Now)), MacExport.SoftwareHeader,
            MacExport.SoftwareRows(facts.ComputerName, [(app, 52_428_800L)], "/Users/demo"));

        var load = FleetSummary.Load(_dir, Now.AddHours(1));

        var computer = Assert.Single(load.Computers);
        Assert.Equal(facts.ComputerName, computer.Name);
        Assert.StartsWith("macOS 15.5", computer.Windows);
        Assert.Contains("74 天沒有安裝 macOS 更新", computer.Concerns);
        Assert.Contains(computer.Concerns, c => c.Contains("FileVault", StringComparison.Ordinal));
        Assert.Contains(computer.Concerns, c => c.Contains("備份", StringComparison.Ordinal));
        Assert.Equal(1, load.SoftwareComputers);
        Assert.Contains(load.SoftwareList, s => s.Name == "LINE" && s.NewestVersion == "9.4.1");
    }

    [Fact]
    public void Export_file_names_never_contain_path_characters() =>
        Assert.Equal("王小明的_MacBook", MacExport.SafeName("王小明的/MacBook"));

    [Fact]
    public void Auto_agent_runs_the_tool_in_the_background_and_refuses_a_temporary_location()
    {
        var plist = MacAutoAgent.BuildPlist("/Applications/電腦維護工具.app/Contents/MacOS/PcMaintenance");
        var d = Assert.IsType<Dictionary<string, object?>>(Plist.Parse(System.Text.Encoding.UTF8.GetBytes(plist)));
        Assert.Equal(MacAutoAgent.Label, d.Text("Label"));
        Assert.Equal(["/Applications/電腦維護工具.app/Contents/MacOS/PcMaintenance", "--auto"], Assert.IsType<List<object?>>(d["ProgramArguments"]));
        Assert.True(d.Flag("RunAtLoad"));

        Assert.NotNull(MacAutoAgent.CheckExecutable("/private/var/folders/x/AppTranslocation/ABC/d/電腦維護工具.app/Contents/MacOS/PcMaintenance"));
        Assert.NotNull(MacAutoAgent.CheckExecutable("/Volumes/電腦維護工具/電腦維護工具.app/Contents/MacOS/PcMaintenance"));
        Assert.Null(MacAutoAgent.CheckExecutable("/Applications/電腦維護工具.app/Contents/MacOS/PcMaintenance"));
    }

    [Fact]
    public async Task Auto_export_skips_a_missing_folder_without_failing()
    {
        var settings = AppSettings.Default with { InventoryFolder = Path.Combine(_dir, "不存在") };
        var runner = new FakeRunner((_, _) => FakeRunner.Ok());
        var result = await MacAutoRun.RunAsync(settings, new FileLog(Path.Combine(_dir, "logs")), runner, Path.Combine(_dir, "app"), DateTimeOffset.Now);

        Assert.Equal(0, result);
        Assert.Empty(runner.Calls);
    }

    [Fact]
    public void Local_snapshots_and_verify_results_are_read()
    {
        var snaps = MacDisks.ParseSnapshots("Snapshots for disk /:\ncom.apple.TimeMachine.2026-12-15-213044.local\ncom.apple.TimeMachine.2026-12-16-093012.local\n");
        Assert.Equal(["2026-12-16-093012", "2026-12-15-213044"], snaps.Select(s => s.Date));
        Assert.Equal(new DateTime(2026, 12, 16, 9, 30, 12), snaps[0].Time);

        Assert.True(MacDisks.Interpret(new CommandResult(0, "The volume appears to be OK.", "", false)).Ok);
        var bad = MacDisks.Interpret(new CommandResult(1, "error: found corruption", "", false));
        Assert.False(bad.Ok);
        Assert.Contains("急救", bad.Message);
    }

    [Fact]
    public async Task Deleting_snapshots_only_passes_checked_dates_to_the_admin_prompt()
    {
        var runner = new FakeRunner((_, _) => FakeRunner.Ok());
        await MacDisks.DeleteSnapshotsAsync(runner,
            [new LocalSnapshot("a", "2026-12-16-093012", null), new LocalSnapshot("b", "2026-12-16; rm -rf ~", null)],
            new FileLog(Path.Combine(_dir, "logs")));

        var call = Assert.Single(runner.Calls);
        Assert.Contains("deletelocalsnapshots 2026-12-16-093012", call);
        Assert.DoesNotContain("rm -rf", call);
    }

    [Fact]
    public async Task Restoring_a_trashed_item_puts_it_back_and_marks_the_record()
    {
        var original = Path.Combine(_dir, "Library", "Application Support", "Example Sync");
        Directory.CreateDirectory(original);
        File.WriteAllText(Path.Combine(original, "data.txt"), "x");
        Assert.True(MacTrash.TryMoveInto(original, Path.Combine(_dir, "Trash"), out var trashed));
        var journal = new ChangeJournal(Path.Combine(_dir, "journal.json"));
        journal.Add(new ChangeRecord
        {
            Kind = ChangeKind.FolderRecycled, Target = original, Description = "移除殘留",
            RestoreData = new() { ["path"] = original, ["trashed"] = trashed! },
        });

        var error = await new MacRestore(new FakeRunner((_, _) => FakeRunner.Ok()), journal, new FileLog(Path.Combine(_dir, "logs")))
            .RestoreAsync(journal.Records[0]);

        Assert.Null(error);
        Assert.True(File.Exists(Path.Combine(original, "data.txt")));
        Assert.True(journal.Records[0].Restored);
    }

    [Fact]
    public async Task Restoring_a_disabled_background_item_enables_it_again()
    {
        var journal = new ChangeJournal(Path.Combine(_dir, "journal.json"));
        journal.Add(new ChangeRecord
        {
            Kind = ChangeKind.MacLaunchItem, Target = "com.example.updater", Description = "停用背景項目",
            RestoreData = new() { ["label"] = "com.example.updater", ["scope"] = "UserAgent", ["enabled"] = "True" },
        });
        var runner = new FakeRunner((_, _) => FakeRunner.Ok());

        var error = await new MacRestore(runner, journal, new FileLog(Path.Combine(_dir, "logs"))).RestoreAsync(journal.Records[0]);

        Assert.Null(error);
        Assert.Contains(runner.Calls, c => c.StartsWith("/bin/launchctl enable gui/", StringComparison.Ordinal) && c.EndsWith("/com.example.updater", StringComparison.Ordinal));
        Assert.True(journal.Records[0].Restored);
    }
}
