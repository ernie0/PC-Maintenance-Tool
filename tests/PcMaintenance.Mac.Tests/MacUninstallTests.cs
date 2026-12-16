using PcMaintenance.Core.Common;
using PcMaintenance.Core.Journal;
using PcMaintenance.Mac.Core.Uninstall;

namespace PcMaintenance.Mac.Tests;

public sealed class MacUninstallTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "mac-uninst-" + Guid.NewGuid().ToString("N"));
    private string Home => Path.Combine(_root, "Users", "demo");

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private string App(string relative, string? bundleId, string version = "1.0", bool appStore = false)
    {
        var app = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.Combine(app, "Contents", "MacOS"));
        File.WriteAllBytes(Path.Combine(app, "Contents", "MacOS", "main"), new byte[1000]);
        if (bundleId is not null)
            File.WriteAllText(Path.Combine(app, "Contents", "Info.plist"), $"""
                <plist version="1.0"><dict>
                <key>CFBundleIdentifier</key><string>{bundleId}</string>
                <key>CFBundleShortVersionString</key><string>{version}</string>
                </dict></plist>
                """);
        if (appStore)
        {
            Directory.CreateDirectory(Path.Combine(app, "Contents", "_MASReceipt"));
            File.WriteAllText(Path.Combine(app, "Contents", "_MASReceipt", "receipt"), "r");
        }
        return app;
    }

    private string Make(string relative, int bytes = 10)
    {
        var path = Path.Combine(Home, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, new byte[bytes]);
        return path;
    }

    [Fact]
    public void Apps_are_listed_with_version_store_and_apple_flags()
    {
        App("Applications/Example.app", "com.example.app", "2.5");
        App("Applications/Vendor Suite/Suite Editor.app", "com.vendor.suite");
        App("Applications/Store Thing.app", "com.store.thing", appStore: true);
        App("Applications/Utilities/Terminal.app", "com.apple.Terminal");
        App("Applications/NoInfo.app", null);
        Directory.CreateDirectory(Path.Combine(_root, "Applications", "Not an app"));

        var apps = MacAppScanner.Scan([Path.Combine(_root, "Applications"), Path.Combine(Home, "Applications")]);
        Assert.Equal(["Example", "NoInfo", "Store Thing", "Suite Editor", "Terminal"], apps.Select(a => a.Name).ToArray());
        Assert.Equal("2.5", apps.Single(a => a.Name == "Example").Version);
        Assert.True(apps.Single(a => a.Name == "Store Thing").IsAppStore);
        Assert.True(apps.Single(a => a.Name == "Terminal").IsApple);
        Assert.Equal(1000, MacAppScanner.SizeOf(apps.Single(a => a.Name == "NoInfo").Path)); // 只有主程式 1000 位元組

        var used = MacAppScanner.ParseLastUsed("2026-11-30 08:15:02 +0000\0(null)\0");
        Assert.Equal(new DateTimeOffset(2026, 11, 30, 8, 15, 2, TimeSpan.Zero).LocalDateTime, used[0]);
        Assert.Null(used[1]);
    }

    [Fact]
    public void Only_exact_leftovers_are_found_and_user_data_is_not_preselected()
    {
        var app = MacAppScanner.Read(App("Applications/Example.app", "com.example.app"))!;
        var other = MacAppScanner.Read(App("Applications/Other.app", "com.other.app"))!;
        Make("Library/Caches/com.example.app/blob", 500);
        Make("Library/Preferences/com.example.app.plist", 20);
        Make("Library/Application Support/Example/data.db", 300);
        Make("Library/Saved Application State/com.example.app.savedState/window.data", 5);
        Make("Library/Caches/com.example.app.helper/x");      // 不是完全同名：不算
        Make("Library/Caches/com.other.app/x");                // 別的 App 的
        Make("Library/Application Support/Google/x");          // 公司共用資料夾
        var agent = Path.Combine(Home, "Library", "LaunchAgents", "com.example.app.agent.plist");
        Directory.CreateDirectory(Path.GetDirectoryName(agent)!);
        File.WriteAllText(agent, """
            <plist version="1.0"><dict><key>Label</key><string>com.example.app.agent</string>
            <key>Program</key><string>/Applications/Example.app/Contents/MacOS/main</string></dict></plist>
            """);

        var found = MacLeftoverScanner.Scan(app, [app, other], Home, root: _root);
        string Rel(MacLeftover l) => Path.GetRelativePath(Home, l.Path).Replace('\\', '/');
        Assert.Equal(
            ["Library/Application Support/Example", "Library/Caches/com.example.app", "Library/LaunchAgents/com.example.app.agent.plist",
             "Library/Preferences/com.example.app.plist", "Library/Saved Application State/com.example.app.savedState"],
            found.Select(Rel).Order(StringComparer.Ordinal).ToArray());
        Assert.False(found.Single(l => Rel(l).StartsWith("Library/Application Support")).DefaultSelected);
        Assert.False(found.Single(l => Rel(l).StartsWith("Library/Preferences")).DefaultSelected);
        Assert.True(found.Single(l => Rel(l).StartsWith("Library/Caches")).DefaultSelected);
        Assert.Equal(500, found.Single(l => Rel(l).StartsWith("Library/Caches")).SizeBytes);

        // 另一個已安裝的 App 也叫 Example：名稱比對就不算
        var twin = app with { Path = Path.Combine(_root, "Users", "demo", "Applications", "Example.app"), BundleId = "com.twin.example" };
        Assert.DoesNotContain(MacLeftoverScanner.Scan(app, [app, twin], Home, root: _root), l => Rel(l).StartsWith("Library/Application Support"));
    }

    [Fact]
    public void Removing_moves_app_and_chosen_leftovers_to_the_trash_and_refuses_running_or_apple_apps()
    {
        var journal = new ChangeJournal(Path.Combine(_root, "journal.json"));
        var remover = new MacAppRemover(journal, new FileLog(Path.Combine(_root, "logs")));
        var app = MacAppScanner.Read(App("Applications/Example.app", "com.example.app"))!;
        var cache = Make("Library/Caches/com.example.app/blob", 500);

        Assert.False(remover.Remove(app, 1000, [], isRunning: true).AppRemoved);
        Assert.True(Directory.Exists(app.Path));
        Assert.False(remover.Remove(app with { IsApple = true, BundleId = "com.apple.x" }, 0, [], false).AppRemoved);

        var outcome = remover.Remove(app, 1000, [new MacLeftover(Path.GetDirectoryName(cache)!, "快取", true, 500)], false);
        Assert.True(outcome.AppRemoved, outcome.Message);
        Assert.Equal(1, outcome.LeftoversRemoved);
        Assert.Equal(1500, outcome.FreedBytes);
        Assert.False(Directory.Exists(app.Path));
        Assert.False(File.Exists(cache));
        Assert.Equal(2, journal.Records.Count);
        Assert.All(journal.Records, r => Assert.Equal(ChangeKind.FolderRecycled, r.Kind));
    }
}
