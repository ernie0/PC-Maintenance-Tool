using System.Runtime.InteropServices;

namespace PcMaintenance.Mac.Core.Platform;

/// <summary>
/// 垃圾桶：Mac 上用系統的 NSFileManager 把項目丟到垃圾桶（Finder 可以「放回原處」）；系統呼叫失敗時改為搬進使用者的 ~/.Trash。
/// 在 Windows 上開發測試時，改搬到暫存資料夾裡的「Mac 垃圾桶（開發用）」，不動真的資源回收筒。
/// </summary>
public static class MacTrash
{
    public static string Folder => OperatingSystem.IsMacOS()
        ? Path.Combine(MacPaths.Home, ".Trash")
        : Path.Combine(Path.GetTempPath(), "PcMaintMacTrash");

    public static bool MoveToTrash(string path)
    {
        if (!File.Exists(path) && !Directory.Exists(path)) return false;
        if (OperatingSystem.IsMacOS() && NativeTrash.TryTrash(path)) return true;
        return TryMoveInto(path, Folder);
    }

    /// <summary>垃圾桶目前的大小與項目數（讀不到時為 0）。</summary>
    public static (long Bytes, long Items) Measure()
    {
        try
        {
            var dir = new DirectoryInfo(Folder);
            if (!dir.Exists) return (0, 0);
            long items = 0, bytes = 0;
            foreach (var entry in dir.EnumerateFileSystemInfos())
            {
                if (entry.Name == ".DS_Store") continue;
                items++;
                bytes += entry is FileInfo f ? f.Length : SizeOf((DirectoryInfo)entry);
            }
            return (bytes, items);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return (0, 0); }
    }

    /// <summary>永久刪除垃圾桶裡的所有項目；有任何一項刪不掉就回傳 false。</summary>
    public static bool Empty()
    {
        var dir = new DirectoryInfo(Folder);
        if (!dir.Exists) return true;
        bool ok = true;
        IEnumerable<FileSystemInfo> entries;
        try { entries = dir.EnumerateFileSystemInfos().ToList(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        foreach (var entry in entries)
        {
            if (entry.Name == ".DS_Store") continue;
            try
            {
                // 符號連結只刪連結本身，不跟進去
                if (entry is DirectoryInfo d && !entry.Attributes.HasFlag(FileAttributes.ReparsePoint)) d.Delete(recursive: true);
                else entry.Delete();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { ok = false; }
        }
        return ok;
    }

    internal static bool TryMoveInto(string path, string trashFolder)
    {
        try
        {
            Directory.CreateDirectory(trashFolder);
            string name = Path.GetFileName(Path.TrimEndingDirectorySeparator(path));
            string target = Path.Combine(trashFolder, name);
            // 同名時比照 Finder 加序號：「報表 2.txt」
            for (int i = 2; File.Exists(target) || Directory.Exists(target); i++)
                target = Path.Combine(trashFolder, $"{Path.GetFileNameWithoutExtension(name)} {i}{Path.GetExtension(name)}");
            if (Directory.Exists(path)) Directory.Move(path, target);
            else File.Move(path, target);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private static long SizeOf(DirectoryInfo dir)
    {
        if (dir.Attributes.HasFlag(FileAttributes.ReparsePoint)) return 0;
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
        long total = 0;
        foreach (var f in dir.EnumerateFiles("*", options)) total += f.Length;
        return total;
    }

    /// <summary>透過 Objective-C 執行環境呼叫 -[NSFileManager trashItemAtURL:resultingItemURL:error:]。</summary>
    private static class NativeTrash
    {
        private const string ObjC = "/usr/lib/libobjc.A.dylib";
        private const string Foundation = "/System/Library/Frameworks/Foundation.framework/Foundation";

        [DllImport(ObjC)] private static extern IntPtr objc_getClass(string name);
        [DllImport(ObjC)] private static extern IntPtr sel_registerName(string name);
        [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern IntPtr Send(IntPtr receiver, IntPtr selector);
        [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern IntPtr Send(IntPtr receiver, IntPtr selector, IntPtr arg);
        [DllImport(ObjC, EntryPoint = "objc_msgSend")]
        [return: MarshalAs(UnmanagedType.I1)]
        private static extern bool SendTrash(IntPtr receiver, IntPtr selector, IntPtr url, IntPtr resultingUrl, out IntPtr error);

        public static bool TryTrash(string path)
        {
            try
            {
                NativeLibrary.TryLoad(Foundation, out _);
                IntPtr pool = Send(Send(objc_getClass("NSAutoreleasePool"), sel_registerName("alloc")), sel_registerName("init"));
                try
                {
                    IntPtr utf8 = Marshal.StringToCoTaskMemUTF8(path);
                    IntPtr nsPath;
                    try { nsPath = Send(objc_getClass("NSString"), sel_registerName("stringWithUTF8String:"), utf8); }
                    finally { Marshal.FreeCoTaskMem(utf8); }
                    IntPtr url = Send(objc_getClass("NSURL"), sel_registerName("fileURLWithPath:"), nsPath);
                    IntPtr manager = Send(objc_getClass("NSFileManager"), sel_registerName("defaultManager"));
                    if (url == IntPtr.Zero || manager == IntPtr.Zero) return false;
                    return SendTrash(manager, sel_registerName("trashItemAtURL:resultingItemURL:error:"), url, IntPtr.Zero, out _);
                }
                finally { if (pool != IntPtr.Zero) Send(pool, sel_registerName("drain")); }
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or MarshalDirectiveException) { return false; }
        }
    }
}
