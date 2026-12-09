using System.Security.Cryptography;
using PcMaintenance.Remote.Core.Protocol;

namespace PcMaintenance.Remote.Core.Tests;

public class FileReassemblerTests
{
    [Fact]
    public void Constructing_does_not_touch_the_disk()
    {
        // 0.8.1 在建構時就建資料夾：程式裝在 Program Files、以一般權限執行時，連線物件一建立就丟「存取被拒」。
        string dir = Path.Combine(Path.GetTempPath(), "pcmr-fr-" + Guid.NewGuid().ToString("N"));
        using var receiver = new FileReassembler(dir);
        Assert.False(Directory.Exists(dir));
    }

    [Fact]
    public void Unwritable_folder_only_skips_the_file()
    {
        string blocked = Path.Combine(Path.GetTempPath(), "pcmr-fr-" + Guid.NewGuid().ToString("N"));
        File.WriteAllText(blocked, "這是檔案不是資料夾"); // 用同名檔案讓資料夾建不起來
        try
        {
            using var receiver = new FileReassembler(blocked);
            receiver.Handle(FileTransferProtocol.EncodeBegin(Guid.NewGuid(), 3, "a.txt")); // 不丟例外
        }
        finally { File.Delete(blocked); }
    }

    [Fact]
    public void Folder_is_created_when_a_file_arrives_and_the_file_is_saved()
    {
        string dir = Path.Combine(Path.GetTempPath(), "pcmr-fr-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var receiver = new FileReassembler(dir);
            string? saved = null;
            receiver.FileSaved += p => saved = p;
            byte[] data = "遠端協助"u8.ToArray();
            var id = Guid.NewGuid();

            receiver.Handle(FileTransferProtocol.EncodeBegin(id, data.Length, "測試.txt"));
            receiver.Handle(FileTransferProtocol.EncodeChunk(id, 0, data));
            receiver.Handle(FileTransferProtocol.EncodeEnd(id, SHA256.HashData(data)));

            Assert.NotNull(saved);
            Assert.Equal(dir, Path.GetDirectoryName(saved));
            Assert.Equal(data, File.ReadAllBytes(saved!));
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void Default_folder_is_in_the_users_downloads()
    {
        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Assert.StartsWith(profile, FileReassembler.DefaultDirectory);
        Assert.EndsWith(Path.Combine("Downloads", "遠端協助收到的檔案"), FileReassembler.DefaultDirectory);
    }
}
