using System.IO.Compression;

namespace PcMaintenance.Remote.Core.Protocol;

/// <summary>
/// 傳資料夾用：把整個資料夾（含資料夾本身這一層）壓成暫存資料夾裡的「資料夾名稱.zip」，傳完由呼叫端用 <see cref="Delete"/> 清掉。
/// 對方收到的是一個 zip 檔，解壓縮後就是原本的資料夾。
/// </summary>
public static class FolderPackage
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "PcMaintRemoteFolders");

    /// <summary>磁碟根目錄（例如整個 C 槽）不壓縮。</summary>
    public static bool CanPackage(string folder)
    {
        string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        return Directory.Exists(full) && !string.IsNullOrEmpty(Path.GetFileName(full));
    }

    /// <summary>壓縮失敗（檔案被鎖、沒有權限）時丟出例外，並清掉做到一半的暫存檔。</summary>
    public static string CreateZip(string folder, CancellationToken ct = default)
    {
        if (!CanPackage(folder)) throw new ArgumentException("只能傳一般資料夾", nameof(folder));
        string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        RemoveLeftovers();
        string dir = Path.Combine(Root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string zip = Path.Combine(dir, Path.GetFileName(full) + ".zip");
        try
        {
            ct.ThrowIfCancellationRequested();
            ZipFile.CreateFromDirectory(full, zip, CompressionLevel.Fastest, includeBaseDirectory: true);
            return zip;
        }
        catch
        {
            Delete(zip);
            throw;
        }
    }

    /// <summary>程式在傳送中被關掉時留下的暫存檔：超過一天的就清掉。</summary>
    private static void RemoveLeftovers()
    {
        try
        {
            if (!Directory.Exists(Root)) return;
            foreach (var dir in new DirectoryInfo(Root).EnumerateDirectories())
                if (dir.CreationTimeUtc < DateTime.UtcNow.AddDays(-1))
                    try { dir.Delete(recursive: true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>刪掉 <see cref="CreateZip"/> 做的暫存檔與它所在的暫存資料夾；刪不掉就留給系統清暫存。</summary>
    public static void Delete(string zip)
    {
        try
        {
            string? dir = Path.GetDirectoryName(zip);
            if (dir is null || !string.Equals(Path.GetDirectoryName(dir), Root, StringComparison.OrdinalIgnoreCase)) return;
            Directory.Delete(dir, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
