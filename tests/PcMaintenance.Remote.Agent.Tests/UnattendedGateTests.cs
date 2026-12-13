using System.Security.Cryptography;
using PcMaintenance.Remote.Agent.Session;
using PcMaintenance.Remote.Core.Crypto;
using PcMaintenance.Remote.Core.Protocol;

namespace PcMaintenance.Remote.Agent.Tests;

public class UnattendedGateTests
{
    private sealed class ManualTime : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 13, 9, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class FakeAuthority : IUnattendedAuthority
    {
        public bool Ready { get; set; } = true;
        public UnattendedDecision Next { get; set; } = new(UnattendedResult.Accepted, ShowIndicator: true);
        public int Calls { get; private set; }
        public UnattendedDecision Evaluate(DirectAuthRequest request, byte[] channelBinding) { Calls++; return Next; }
    }

    private static readonly byte[] Binding = RandomNumberGenerator.GetBytes(32);

    private sealed class Harness
    {
        public ManualTime Time { get; } = new();
        public FakeAuthority Authority { get; } = new();
        public List<ConsentRequest> Asked { get; } = [];
        public int Waits { get; private set; }
        public ConnectionGate Gate { get; }

        public Harness() => Gate = new ConnectionGate((req, _) => { Asked.Add(req); return Task.FromResult(true); }, Time, Authority);

        public Task<DirectAuthDecision> TryUnattended(string password = "pw") =>
            Gate.DecideAsync(
                new DirectAuthRequest { AdminName = "資訊人員甲", UnattendedPassword = password, ControllerPublicKey = [1], ControllerSignature = [2] },
                "123456", "192.168.1.9", () => { Waits++; return Task.CompletedTask; }, CancellationToken.None, Binding);

        public Task<DirectAuthDecision> TryTicket(string? ticket) =>
            Gate.DecideAsync(new DirectAuthRequest { ResumeTicket = ticket }, "123456", "192.168.1.9",
                () => Task.CompletedTask, CancellationToken.None, Binding);
    }

    [Fact]
    public async Task Accepted_unattended_connects_without_asking_consent()
    {
        var h = new Harness();
        var decision = await h.TryUnattended();

        Assert.True(decision.Accept);
        Assert.True(decision.Unattended);
        Assert.True(decision.ShowIndicator);
        Assert.False(string.IsNullOrEmpty(decision.ResumeTicket));
        Assert.Empty(h.Asked);   // 沒有人按允許
        Assert.Equal(0, h.Waits);
        Assert.Equal(1, h.Authority.Calls);
    }

    [Fact]
    public async Task Disabled_authority_is_rejected_and_not_evaluated()
    {
        var h = new Harness();
        h.Authority.Ready = false;
        var decision = await h.TryUnattended();

        Assert.False(decision.Accept);
        Assert.Contains("沒有開啟無人值守", decision.Reason);
        Assert.Equal(0, h.Authority.Calls);
    }

    [Fact]
    public async Task Not_paired_is_rejected_with_pairing_guidance()
    {
        var h = new Harness();
        h.Authority.Next = new UnattendedDecision(UnattendedResult.NotPaired);
        var decision = await h.TryUnattended();

        Assert.False(decision.Accept);
        Assert.Contains("配對", decision.Reason);
    }

    [Fact]
    public async Task Bad_signature_is_rejected()
    {
        var h = new Harness();
        h.Authority.Next = new UnattendedDecision(UnattendedResult.SignatureInvalid);
        var decision = await h.TryUnattended();

        Assert.False(decision.Accept);
        Assert.Contains("身分", decision.Reason);
    }

    [Fact]
    public async Task Too_many_wrong_unattended_passwords_lock_out_and_notify()
    {
        var h = new Harness();
        h.Authority.Next = new UnattendedDecision(UnattendedResult.WrongPassword);
        string? notice = null;
        h.Gate.Notice += n => notice = n;

        for (int i = 0; i < ConnectionGate.MaxFailedAttempts; i++)
            Assert.False((await h.TryUnattended("wrong")).Accept);
        Assert.NotNull(notice);

        // 鎖定期間即使密碼正確也先擋著（authority 不會被呼叫）
        h.Authority.Next = new UnattendedDecision(UnattendedResult.Accepted);
        int callsBefore = h.Authority.Calls;
        var locked = await h.TryUnattended();
        Assert.False(locked.Accept);
        Assert.Equal(callsBefore, h.Authority.Calls);

        // 過了鎖定時間就能連
        h.Time.Now += ConnectionGate.LockoutDuration + TimeSpan.FromSeconds(1);
        Assert.True((await h.TryUnattended()).Accept);
    }

    [Fact]
    public async Task A_resume_ticket_from_an_unattended_session_reconnects_without_re_evaluating()
    {
        var h = new Harness();
        var first = await h.TryUnattended();
        h.Gate.SessionStarted();
        h.Gate.SessionEnded();
        h.Time.Now += TimeSpan.FromSeconds(20);

        int callsBefore = h.Authority.Calls;
        var resumed = await h.TryTicket(first.ResumeTicket);

        Assert.True(resumed.Accept);
        Assert.Equal(callsBefore, h.Authority.Calls); // 用票重連不再走無人值守判斷
        Assert.NotEqual(first.ResumeTicket, resumed.ResumeTicket);
    }

    [Fact]
    public async Task With_a_real_store_a_paired_controller_connects_and_an_unknown_one_does_not()
    {
        string path = Path.Combine(Path.GetTempPath(), "pcm-gate-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            var store = new UnattendedStore(path);
            store.SetEnabled(true);
            store.SetPassword("工地-A1");
            store.SetAllowNewPairing(true);
            var gate = new ConnectionGate((_, _) => Task.FromResult(true), new ManualTime(), store);

            using var known = ControllerIdentity.Create();
            using var stranger = ControllerIdentity.Create();

            DirectAuthRequest Req(ControllerIdentity id, string pw) => new()
            {
                AdminName = "資訊人員",
                UnattendedPassword = pw,
                ControllerPublicKey = id.PublicKey,
                ControllerSignature = id.SignChannel(Binding),
            };

            // 已知控制端在開放配對時連上並被登錄
            var ok = await gate.DecideAsync(Req(known, "工地-A1"), "123456", "192.168.1.9", () => Task.CompletedTask, CancellationToken.None, Binding);
            Assert.True(ok.Accept);

            // 關閉配對後，陌生控制端即使密碼對也連不上
            store.SetAllowNewPairing(false);
            var no = await gate.DecideAsync(Req(stranger, "工地-A1"), "123456", "192.168.1.9", () => Task.CompletedTask, CancellationToken.None, Binding);
            Assert.False(no.Accept);

            // 密碼錯的已知控制端也連不上
            var wrong = await gate.DecideAsync(Req(known, "錯的"), "123456", "192.168.1.9", () => Task.CompletedTask, CancellationToken.None, Binding);
            Assert.False(wrong.Accept);
        }
        finally { File.Delete(path); }
    }
}
