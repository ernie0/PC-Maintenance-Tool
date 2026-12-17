using System.IO.Compression;
using PcMaintenance.Remote.Core.Protocol;

namespace PcMaintenance.Remote.Core.Tests;

public class FolderPackageTests
{
    [Fact]
    public void A_folder_becomes_one_zip_named_after_it_and_the_temp_copy_is_removed_afterwards()
    {
        string source = Path.Combine(Path.GetTempPath(), "fp-test-" + Guid.NewGuid().ToString("N"), "報表資料夾");
        Directory.CreateDirectory(Path.Combine(source, "子資料夾"));
        File.WriteAllText(Path.Combine(source, "a.txt"), "甲");
        File.WriteAllText(Path.Combine(source, "子資料夾", "b.txt"), "乙");
        try
        {
            string zip = FolderPackage.CreateZip(source + Path.DirectorySeparatorChar);
            Assert.Equal("報表資料夾.zip", Path.GetFileName(zip));
            using (var archive = ZipFile.OpenRead(zip))
                Assert.Equal(["報表資料夾/a.txt", "報表資料夾/子資料夾/b.txt"],
                    archive.Entries.Where(e => e.Name.Length > 0).Select(e => e.FullName.Replace('\\', '/')).Order(StringComparer.Ordinal));

            FolderPackage.Delete(zip);
            Assert.False(Directory.Exists(Path.GetDirectoryName(zip)));
            Assert.True(Directory.Exists(source)); // 原資料夾不動
        }
        finally { Directory.Delete(Path.GetDirectoryName(source)!, recursive: true); }
    }

    [Fact]
    public void A_whole_drive_or_missing_folder_is_not_packaged()
    {
        Assert.False(FolderPackage.CanPackage(Path.GetPathRoot(Path.GetTempPath())!));
        Assert.False(FolderPackage.CanPackage(Path.Combine(Path.GetTempPath(), "不存在-" + Guid.NewGuid().ToString("N"))));
    }

    [Fact]
    public void Delete_only_touches_its_own_temp_folders()
    {
        string other = Path.Combine(Path.GetTempPath(), "fp-keep-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(other);
        string file = Path.Combine(other, "x.zip");
        File.WriteAllText(file, "x");
        try
        {
            FolderPackage.Delete(file);
            Assert.True(File.Exists(file));
        }
        finally { Directory.Delete(other, recursive: true); }
    }
}
