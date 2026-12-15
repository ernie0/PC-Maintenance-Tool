using PcMaintenance.Remote.Agent.Session;

namespace PcMaintenance.Remote.Agent.Tests;

/// <summary>
/// 當責紀錄不能被連得到這台的人拿來寫滿磁碟或洗掉：被拒的嘗試有流量限制與大小上限，被接受的連線一律記得進去。
/// </summary>
public sealed class UnattendedAuditTests : IDisposable
{
    private readonly UnattendedTestFolder _folder = new();
    private readonly TestClock _clock = new();

    public void Dispose() => _folder.Dispose();

    private UnattendedAudit NewAudit() => new(_folder.AuditPath, _clock);

    private UnattendedAuditEntry Entry(UnattendedResult result, string label = "甲") =>
        new() { Utc = _clock.Now, Result = result.ToString(), Label = label };

    /// <summary>把紀錄檔墊到指定大小（每行都是合法的一筆舊紀錄）。</summary>
    private void Pad(long bytes)
    {
        string line = "{\"Utc\":\"2026-01-01T00:00:00+00:00\",\"Result\":\"Accepted\",\"Label\":\"舊紀錄" + new string('x', 200) + "\"}\n";
        byte[] chunk = System.Text.Encoding.UTF8.GetBytes(line);
        using var stream = new FileStream(_folder.AuditPath, FileMode.Append, FileAccess.Write);
        while (stream.Length < bytes) stream.Write(chunk, 0, chunk.Length);
    }

    [Fact]
    public void A_flood_of_rejected_attempts_is_capped_and_the_gap_is_noted()
    {
        var audit = NewAudit();
        for (int i = 0; i < UnattendedAudit.RejectedBurst + 7; i++)
            audit.Record(Entry(UnattendedResult.NotPaired));

        Assert.Equal(UnattendedAudit.RejectedBurst, File.ReadAllLines(_folder.AuditPath).Length);

        // 過一陣子恢復額度；下一筆會註明中間有幾筆沒記
        _clock.Now += UnattendedAudit.RejectedRefill;
        audit.Record(Entry(UnattendedResult.WrongPassword, "之後的嘗試"));

        var latest = audit.Recent(1).Single();
        Assert.Equal("之後的嘗試", latest.Label);
        Assert.Equal(7, latest.Suppressed);
    }

    [Fact]
    public void A_flood_of_pairing_requests_is_capped_without_using_up_the_allowance_for_rejections()
    {
        var audit = NewAudit();
        for (int i = 0; i < UnattendedAudit.RequestBurst + 30; i++)
            audit.Record(Entry(UnattendedResult.PairingRequested));

        Assert.Equal(UnattendedAudit.RequestBurst, File.ReadAllLines(_folder.AuditPath).Length);

        // 被拒的嘗試另外算額度；系統管理員對要求的處理一律記
        audit.Record(Entry(UnattendedResult.WrongPassword, "被拒的照樣記"));
        audit.Record(new UnattendedAuditEntry { Utc = _clock.Now, Result = UnattendedAudit.PairingDismissed, Label = "系統管理員的處理" });

        Assert.Equal(new[] { "系統管理員的處理", "被拒的照樣記" }, audit.Recent(2).Select(e => e.Label).ToArray());
    }

    [Fact]
    public void Accepted_connections_are_recorded_even_during_a_flood()
    {
        var audit = NewAudit();
        for (int i = 0; i < UnattendedAudit.RejectedBurst + 50; i++)
            audit.Record(Entry(UnattendedResult.NotPaired));

        audit.Record(Entry(UnattendedResult.Accepted, "真的連進來的"));
        audit.Record(Entry(UnattendedResult.PairingRequested, "要求配對的"));

        var recent = audit.Recent(2);
        Assert.Equal(new[] { "要求配對的", "真的連進來的" }, recent.Select(e => e.Label).ToArray());
        Assert.Equal(50, recent[1].Suppressed); // 被擋掉的筆數記在下一筆寫得進去的紀錄上
    }

    [Fact]
    public void A_large_record_stops_taking_rejected_attempts_but_still_takes_accepted_ones()
    {
        Pad(UnattendedAudit.RejectedCapBytes);
        var audit = NewAudit();
        long before = new FileInfo(_folder.AuditPath).Length;

        audit.Record(Entry(UnattendedResult.WrongPassword));
        Assert.Equal(before, new FileInfo(_folder.AuditPath).Length);

        audit.Record(Entry(UnattendedResult.Accepted, "仍然記得進去"));
        Assert.Equal("仍然記得進去", audit.Recent(1).Single().Label);
    }

    [Fact]
    public void A_full_record_takes_nothing_more()
    {
        Pad(UnattendedAudit.HardCapBytes);
        var audit = NewAudit();
        long before = new FileInfo(_folder.AuditPath).Length;

        audit.Record(Entry(UnattendedResult.Accepted));

        Assert.Equal(before, new FileInfo(_folder.AuditPath).Length);
    }

    [Fact]
    public void Recent_reads_the_end_of_a_big_record_without_choking_on_the_cut()
    {
        Pad(1024 * 1024); // 比一次讀取的尾段大得多
        var audit = NewAudit();
        audit.Record(Entry(UnattendedResult.Accepted, "最新的一筆"));

        var recent = audit.Recent(3);
        Assert.Equal(3, recent.Count);
        Assert.Equal("最新的一筆", recent[0].Label);
        Assert.StartsWith("舊紀錄", recent[1].Label);
    }

    [Fact]
    public void Trimming_keeps_the_latest_entries()
    {
        Pad(2 * 1024 * 1024);
        var audit = NewAudit();
        audit.Record(Entry(UnattendedResult.Accepted, "最新的一筆"));

        audit.TrimIfLarge();

        Assert.True(new FileInfo(_folder.AuditPath).Length <= 256 * 1024);
        Assert.Equal("最新的一筆", audit.Recent(1).Single().Label);
        Assert.All(File.ReadAllLines(_folder.AuditPath), line => Assert.StartsWith("{", line)); // 沒有留下被切一半的行
        Assert.Empty(Directory.GetFiles(_folder.Directory, "*.tmp"));
    }
}
