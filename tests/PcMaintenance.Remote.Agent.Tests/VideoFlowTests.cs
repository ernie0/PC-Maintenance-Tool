using PcMaintenance.Remote.Agent.Session;
using PcMaintenance.Remote.Core.Protocol;

namespace PcMaintenance.Remote.Agent.Tests;

public class VideoFlowTests
{
    private const long Tick = 333_333; // 一張畫面的時間戳間隔（30 張／秒）

    [Fact]
    public void Without_acks_only_the_local_backlog_matters()
    {
        var flow = new VideoFlow(4000, 0);
        Assert.True(flow.ShouldCapture(localBacklog: 1, nowMs: 0));
        Assert.False(flow.ShouldCapture(localBacklog: 2, nowMs: 33));
        flow.OnFrameSent(0, 10_000, 0);
        Assert.True(flow.ShouldCapture(localBacklog: 0, nowMs: 5_000)); // 沒有回報的舊控制端：不會因為沒回報而停
    }

    [Fact]
    public void Skips_while_the_oldest_unacked_frame_waits_longer_than_min_rtt_plus_allowance()
    {
        var flow = new VideoFlow(4000, 0);
        flow.OnFrameSent(0, 10_000, 0);
        flow.OnAck(0, 50); // 最短來回 50 ms
        flow.OnFrameSent(Tick, 10_000, 100);

        Assert.True(flow.ShouldCapture(0, 100 + 50 + VideoFlow.QueueAllowanceMs));
        Assert.False(flow.ShouldCapture(0, 100 + 50 + VideoFlow.QueueAllowanceMs + 1));

        flow.OnAck(Tick, 320);
        Assert.True(flow.ShouldCapture(0, 321));
    }

    [Fact]
    public void A_later_ack_also_clears_earlier_frames()
    {
        var flow = new VideoFlow(4000, 0);
        flow.OnFrameSent(0, 10_000, 0);
        flow.OnAck(0, 40);
        flow.OnFrameSent(Tick, 10_000, 100);
        flow.OnFrameSent(2 * Tick, 10_000, 133);
        flow.OnAck(2 * Tick, 200); // 中間那張解碼器沒輸出也算送到
        Assert.True(flow.ShouldCapture(0, 1_000));
    }

    [Fact]
    public void Falls_back_to_local_backlog_when_acks_stop()
    {
        var flow = new VideoFlow(4000, 0);
        flow.OnFrameSent(0, 10_000, 0);
        flow.OnAck(0, 30);
        flow.OnFrameSent(Tick, 10_000, 100);
        Assert.False(flow.ShouldCapture(0, 1_000));
        Assert.True(flow.ShouldCapture(0, 30 + VideoFlow.AckTimeoutMs + 1));
        Assert.False(flow.AcksSeen);
    }

    [Fact]
    public void Hello_makes_the_first_frame_wait_for_its_ack()
    {
        var flow = new VideoFlow(4000, 0);
        flow.OnAck(StreamFeedback.HelloTimestamp, 0); // 新版控制端：還沒有任何畫面就先說會回報
        Assert.True(flow.AcksSeen);
        flow.OnFrameSent(0, 200_000, 10); // 第一張關鍵影格，慢網路要送好幾秒
        Assert.True(flow.ShouldCapture(0, 400));
        Assert.False(flow.ShouldCapture(0, 1_000)); // 還沒量到來回時間時，最多等 300＋150 ms
    }

    [Fact]
    public void Congestion_moves_bitrate_toward_what_got_through_at_most_halving_each_second()
    {
        var flow = new VideoFlow(4000, 0);
        double now = 0;
        long ts = 0;
        // 每秒想拍 30 張、一半因塞車跳過，實際送到約 1,000 kbps
        int[] expected = [2000, 1000, 850];
        foreach (int want in expected)
        {
            for (int i = 0; i < 10; i++) { flow.OnFrameSent(ts, 12_500, now + i * 33); flow.OnAck(ts, now + i * 33 + 40); ts += Tick; }
            for (int i = 0; i < 15; i++) flow.ShouldCapture(0, now + 500);
            for (int i = 0; i < 15; i++) flow.ShouldCapture(5, now + 500);
            now += 1_000;
            Assert.Equal(want, flow.Tick(now));
        }
        Assert.True(flow.Stats.Reduced);
    }

    [Fact]
    public void Bitrate_never_drops_below_the_floor()
    {
        var flow = new VideoFlow(4000, 0);
        for (int w = 1; w <= 20; w++)
        {
            for (int i = 0; i < 30; i++) flow.ShouldCapture(5, w * 1000 - 10);
            flow.Tick(w * 1000);
        }
        Assert.Equal(VideoFlow.MinBitrateKbps, flow.BitrateKbps);
    }

    [Fact]
    public void Smooth_windows_that_use_the_bandwidth_raise_bitrate_back_to_the_setting()
    {
        var flow = new VideoFlow(4000, 0);
        for (int i = 0; i < 30; i++) flow.ShouldCapture(5, 900);
        flow.Tick(1_000); // 塞車而且什麼都沒送到：一次降一半
        int lowered = flow.BitrateKbps;
        Assert.True(lowered < 4000);

        double now = 1_000;
        long ts = 0;
        for (int w = 0; w < 12 && flow.BitrateKbps < 4000; w++)
        {
            for (int i = 0; i < 30; i++)
            {
                Assert.True(flow.ShouldCapture(0, now));
                flow.OnFrameSent(ts, flow.BitrateKbps * 1000 / 8 / 30, now); // 用滿目前的位元率
                flow.OnAck(ts, now + 20);
                ts += Tick; now += 33.4;
            }
            flow.Tick(now);
        }
        Assert.Equal(4000, flow.BitrateKbps);
        Assert.False(flow.Stats.Reduced);
    }

    [Fact]
    public void Idle_screen_does_not_raise_bitrate()
    {
        var flow = new VideoFlow(4000, 0);
        for (int i = 0; i < 30; i++) flow.ShouldCapture(5, 900);
        flow.Tick(1_000);
        int lowered = flow.BitrateKbps;
        for (int w = 2; w <= 10; w++) flow.Tick(w * 1_000); // 畫面沒變、什麼都沒送
        Assert.Equal(lowered, flow.BitrateKbps);
    }

    [Fact]
    public void Stats_report_smoothed_rtt_and_frames_per_second()
    {
        var flow = new VideoFlow(4000, 0);
        for (int i = 0; i < 30; i++)
        {
            flow.ShouldCapture(0, i * 33.3);
            flow.OnFrameSent(i * Tick, 5_000, i * 33.3);
            flow.OnAck(i * Tick, i * 33.3 + 60);
        }
        flow.Tick(1_000);
        Assert.Equal(60, flow.Stats.RttMs);
        Assert.Equal(30, flow.Stats.FramesPerSecond);
        Assert.False(flow.Stats.Reduced);
    }
}
