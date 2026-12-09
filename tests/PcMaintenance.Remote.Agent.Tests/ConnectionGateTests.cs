using PcMaintenance.Remote.Agent.Session;
using PcMaintenance.Remote.Core.Protocol;

namespace PcMaintenance.Remote.Agent.Tests;

public class ConnectionGateTests
{
    private sealed class ManualTime : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 9, 9, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Harness
    {
        public ManualTime Time { get; } = new();
        public List<ConsentRequest> Asked { get; } = [];
        public bool Allow { get; set; } = true;
        public int Waits { get; private set; }
        public ConnectionGate Gate { get; }

        public Harness() => Gate = new ConnectionGate((req, _) => { Asked.Add(req); return Task.FromResult(Allow); }, Time);

        public Task<DirectAuthDecision> TryPassword(string password) =>
            Gate.DecideAsync(new DirectAuthRequest { AdminName = "王小明", Password = password }, "123456", "127.0.0.1",
                () => { Waits++; return Task.CompletedTask; }, CancellationToken.None);

        public Task<DirectAuthDecision> TryTicket(string? ticket) =>
            Gate.DecideAsync(new DirectAuthRequest { AdminName = "王小明", ResumeTicket = ticket }, "123456", "127.0.0.1",
                () => Task.CompletedTask, CancellationToken.None);
    }

    [Fact]
    public void Password_is_six_digits()
    {
        var h = new Harness();
        Assert.Matches("^[0-9]{6}$", h.Gate.Password);
    }

    [Fact]
    public async Task Correct_password_asks_consent_then_accepts_with_ticket_and_new_password()
    {
        var h = new Harness();
        string password = h.Gate.Password;
        bool changed = false;
        h.Gate.PasswordChanged += () => changed = true;

        var decision = await h.TryPassword(password[..3] + " " + password[3..]); // 對方念的時候常會加空白

        Assert.True(decision.Accept);
        Assert.False(string.IsNullOrEmpty(decision.ResumeTicket));
        var asked = Assert.Single(h.Asked);
        Assert.Equal("王小明", asked.AdminName);
        Assert.Equal("123456", asked.VerificationCode);
        Assert.Equal(1, h.Waits);
        Assert.True(changed);
        Assert.NotEqual(password, h.Gate.Password); // 密碼只能用一次
    }

    [Fact]
    public async Task Wrong_password_is_rejected_without_bothering_the_user()
    {
        var h = new Harness();
        string wrong = h.Gate.Password == "000000" ? "111111" : "000000";
        var decision = await h.TryPassword(wrong);
        Assert.False(decision.Accept);
        Assert.Equal("密碼錯誤", decision.Reason);
        Assert.Empty(h.Asked);
        Assert.Equal(0, h.Waits);
    }

    [Fact]
    public async Task Denied_consent_keeps_the_password_for_another_try()
    {
        var h = new Harness { Allow = false };
        string password = h.Gate.Password;
        var decision = await h.TryPassword(password);
        Assert.False(decision.Accept);
        Assert.Equal("對方拒絕了連線", decision.Reason);
        Assert.Equal(password, h.Gate.Password);
    }

    [Fact]
    public async Task Too_many_wrong_passwords_change_the_password_and_lock_for_a_minute()
    {
        var h = new Harness();
        string original = h.Gate.Password;
        string wrong = original == "000000" ? "111111" : "000000";
        string? notice = null;
        h.Gate.Notice += n => notice = n;

        for (int i = 0; i < ConnectionGate.MaxFailedAttempts; i++)
            Assert.False((await h.TryPassword(wrong)).Accept);

        Assert.NotEqual(original, h.Gate.Password);
        Assert.NotNull(notice);

        // 鎖定期間連新密碼也不收
        var locked = await h.TryPassword(h.Gate.Password);
        Assert.False(locked.Accept);
        Assert.Empty(h.Asked);

        h.Time.Now += ConnectionGate.LockoutDuration + TimeSpan.FromSeconds(1);
        Assert.True((await h.TryPassword(h.Gate.Password)).Accept);
    }

    [Fact]
    public async Task Ticket_resumes_without_consent_shortly_after_disconnect()
    {
        var h = new Harness();
        var first = await h.TryPassword(h.Gate.Password);
        h.Gate.SessionStarted();
        h.Time.Now += TimeSpan.FromHours(1); // 連線中票一直有效
        h.Gate.SessionEnded();
        h.Time.Now += TimeSpan.FromSeconds(30);

        var resumed = await h.TryTicket(first.ResumeTicket);

        Assert.True(resumed.Accept);
        Assert.Single(h.Asked); // 只有第一次問過
        Assert.NotEqual(first.ResumeTicket, resumed.ResumeTicket); // 換新票
        Assert.False((await h.TryTicket(first.ResumeTicket)).Accept); // 舊票不能再用
    }

    [Fact]
    public async Task Ticket_expires_after_resume_window()
    {
        var h = new Harness();
        var first = await h.TryPassword(h.Gate.Password);
        h.Gate.SessionStarted();
        h.Gate.SessionEnded();
        h.Time.Now += ConnectionGate.ResumeWindow + TimeSpan.FromSeconds(1);

        Assert.False((await h.TryTicket(first.ResumeTicket)).Accept);
    }

    [Fact]
    public async Task Revoked_ticket_is_rejected()
    {
        var h = new Harness();
        var first = await h.TryPassword(h.Gate.Password);
        h.Gate.SessionStarted();
        h.Gate.RevokeResume(); // 被控端按「中斷連線」
        h.Gate.SessionEnded();

        var resumed = await h.TryTicket(first.ResumeTicket);
        Assert.False(resumed.Accept);
        Assert.Contains("索取新密碼", resumed.Reason);
    }

    [Fact]
    public async Task Missing_password_is_rejected()
    {
        var h = new Harness();
        Assert.False((await h.TryPassword("")).Accept);
        Assert.Empty(h.Asked);
    }

    [Fact]
    public void Agent_code_is_nine_digits_and_stable()
    {
        Assert.Matches("^[1-9][0-9]{8}$", AgentCode.FromSeed("abc"));
        Assert.Equal(AgentCode.FromSeed("abc"), AgentCode.FromSeed("abc"));
        Assert.NotEqual(AgentCode.FromSeed("abc"), AgentCode.FromSeed("abd"));
        Assert.Matches("^[1-9][0-9]{8}$", AgentCode.ForThisComputer());
        Assert.Equal(AgentCode.ForThisComputer(), AgentCode.ForThisComputer());
    }
}
