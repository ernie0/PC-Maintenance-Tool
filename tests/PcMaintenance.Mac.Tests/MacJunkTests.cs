using PcMaintenance.Core.Common;
using PcMaintenance.Core.Junk;
using PcMaintenance.Mac.Core.Junk;
using PcMaintenance.Mac.Core.Platform;

namespace PcMaintenance.Mac.Tests;

public sealed class MacJunkTests : IDisposable
{
    private readonly string _home = Path.Combine(Path.GetTempPath(), "mac-junk-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_home)) Directory.Delete(_home, recursive: true);
    }

    private string Old(string relative, int bytes = 100)
    {
        string path = Path.Combine(_home, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, new byte[bytes]);
        File.SetCreationTimeUtc(path, DateTime.UtcNow.AddDays(-3));
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-3));
        return path;
    }

    [Fact]
    public void Caches_logs_and_installers_are_found_once_and_recent_files_are_kept()
    {
        Old("Library/Caches/com.example.app/blob.bin", 1000);
        Old("Library/Caches/Google/Chrome/Default/Cache/data_1", 2000);
        Old("Library/Logs/Example/run.log", 300);
        Old("Library/Logs/DiagnosticReports/Example.crash", 400);
        Old("Downloads/Installer.dmg", 5000);
        Old("Downloads/報表.xlsx", 50);
        string recent = Path.Combine(_home, "Library/Caches/com.example.app/new.bin");
        File.WriteAllBytes(recent, new byte[700]);

        var catalog = MacJunkCatalog.Build(_home);
        var scanner = new JunkScanner(AppSettings.Default, _ => false);
        long Bytes(string id) => scanner.Scan(catalog.Single(c => c.Id == id), isElevated: false).TotalBytes;

        Assert.Equal(1000, Bytes("mac-app-caches"));      // 瀏覽器的不重複算、新的檔案不清
        Assert.Equal(2000, Bytes("mac-browser-caches"));
        Assert.Equal(300, Bytes("mac-logs"));              // 不含當機報告
        Assert.Equal(400, Bytes("mac-crash-reports"));
        Assert.Equal(5000, Bytes("mac-download-installers")); // 只算 .dmg／.pkg
        Assert.False(catalog.Single(c => c.Id == "mac-download-installers").DefaultSelected);
        Assert.False(catalog.Single(c => c.Id == "mac-trash").DefaultSelected);
    }

    [Fact]
    public void Browser_caches_wait_while_the_browser_is_open()
    {
        Old("Library/Caches/Google/Chrome/Default/Cache/data_1", 2000);
        var category = MacJunkCatalog.Build(_home).Single(c => c.Id == "mac-browser-caches");

        var whileOpen = new JunkScanner(AppSettings.Default, name => name == "Google Chrome").Scan(category, false);
        Assert.False(whileOpen.CanClean);
        Assert.Contains("瀏覽器", whileOpen.Warning);

        var closed = new JunkScanner(AppSettings.Default, _ => false).Scan(category, false);
        var result = new JunkCleaner(AppSettings.Default, null, _ => false).Clean(closed);
        Assert.Equal(1, result.Deleted);
        Assert.False(File.Exists(Path.Combine(_home, "Library/Caches/Google/Chrome/Default/Cache/data_1")));
    }

    [Fact]
    public void Moving_to_the_trash_never_overwrites_an_item_with_the_same_name()
    {
        string trash = Path.Combine(_home, ".Trash");
        string first = Old("Documents/報表.txt"), second = Old("Desktop/報表.txt");
        Assert.True(MacTrash.TryMoveInto(first, trash));
        Assert.True(MacTrash.TryMoveInto(second, trash));
        Assert.True(File.Exists(Path.Combine(trash, "報表.txt")));
        Assert.True(File.Exists(Path.Combine(trash, "報表 2.txt")));
        Assert.False(File.Exists(first));
    }
}
